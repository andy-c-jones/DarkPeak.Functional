using System.Collections.Concurrent;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using DarkPeak.Functional.Messaging.Contracts;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Core.Interfaces;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

// The whole transport contract against ElasticMQ, an SQS-compatible broker that runs in a container. This is the run that says the SQS protocol
// the transport speaks (and SqsTransportAgainstFakeShould's fake imitates) is the one a real broker accepts. It needs Docker, like the other
// container-backed suites in this repository, and CI provides it; set DARKPEAK_SQS_ENDPOINT to the URL of an SQS-compatible endpoint that is
// already running (an ElasticMQ service container, LocalStack) to use that instead of starting one.
[InheritsTests]
[ClassDataSource<ElasticMqFixture>(Shared = SharedType.PerClass)]
public sealed class SqsTransportShould(ElasticMqFixture elasticMq) : TransportContract
{
    protected override Task<ITransportHarness> CreateHarnessAsync() => Task.FromResult<ITransportHarness>(new ElasticMqHarness(elasticMq.ServiceUrl));

    private sealed class ElasticMqHarness : ITransportHarness
    {
        private readonly AmazonSQSClient _client;
        private readonly SqsTransport _transport;
        private readonly SqsQueues _topology;
        private readonly ConcurrentQueue<string> _declared = new();

        public ElasticMqHarness(string serviceUrl)
        {
            _client = new AmazonSQSClient(
                new BasicAWSCredentials("darkpeak", "darkpeak"),
                new AmazonSQSConfig { ServiceURL = serviceUrl, AuthenticationRegion = "us-east-1" });

            // The endpoint may be shared with other work, so this run touches only what it created: its reply queues carry a prefix of its own and
            // the sweep of abandoned reply queues, which lists and may delete queues by prefix and tag, is off. Everything else the run deletes
            // by its exact name.
            var options = new SqsOptions
            {
                ReceiveWait = TimeSpan.FromSeconds(2),
                ReplyPollWait = TimeSpan.FromSeconds(2),
                ReplyQueuePrefix = $"dp-r{Guid.NewGuid():N}-"[..20],
                SweepReplyQueues = false,
            };

            _transport = new SqsTransport(_client, options);
            _topology = new SqsQueues(_client, options, TimeProvider.System, NullLogger.Instance);
        }

        public IMessageTransport Transport => _transport;

        public IRequestReplyTransport RequestReply => _transport;

        public IDeadLetterTransport DeadLetters => _transport;

        public string? UnroutableDestination => $"dp-missing-{Guid.NewGuid():N}";

        public TimeSpan Patience => TimeSpan.FromSeconds(30);

        public TimeSpan Quiet => TimeSpan.FromMilliseconds(1500);

        public TimeSpan ShortDelay => TimeSpan.FromSeconds(2);

        public string NewQueue() => Declare($"dp-{Guid.NewGuid():N}", ordered: false);

        public string NewOrderedQueue() => Declare($"dp-{Guid.NewGuid():N}.fifo", ordered: true);

        public async ValueTask DisposeAsync()
        {
            // The transport deletes the reply queues it opened; the queues this test declared are deleted by their exact names, and nothing else is.
            await _transport.DisposeAsync();
            foreach (var name in _declared)
            {
                foreach (var queue in new[] { name, _topology.DeadLetterNameOf(name) })
                    await DeleteAsync(queue);
            }

            _client.Dispose();
        }

        // The queue and its dead-letter queue are declared the way the transport declares them for a consumer, which a test that sends
        // before it consumes needs.
        private string Declare(string name, bool ordered)
        {
            _topology
                .PrepareConsumerAsync(new ConsumeEndpoint { Queue = name, Name = name, Ordered = ordered }, CancellationToken.None)
                .GetAwaiter()
                .GetResult();

            _declared.Enqueue(name);
            return name;
        }

        private Task DeleteAsync(string name) => QueueCleanup.DeleteAsync(_client, name);
    }
}

/// <summary>Deletes the queues a test run created, by their exact names, and nothing else.</summary>
internal static class QueueCleanup
{
    /// <summary>Deletes one queue. A queue that is already gone is what the cleanup wants; any other failure is a real problem and is not hidden.</summary>
    /// <param name="client">The client.</param>
    /// <param name="name">The exact queue name.</param>
    /// <returns>A task that completes once the queue is gone.</returns>
    public static async Task DeleteAsync(IAmazonSQS client, string name)
    {
        try
        {
            var url = await client.GetQueueUrlAsync(new GetQueueUrlRequest { QueueName = name });
            await client.DeleteQueueAsync(new DeleteQueueRequest { QueueUrl = url.QueueUrl });
        }
        catch (Exception exception) when (SqsErrors.IsQueueMissing(exception))
        {
        }
    }
}

/// <summary>An ElasticMQ container shared by the contract tests of one class, or the endpoint named by <c>DARKPEAK_SQS_ENDPOINT</c>.</summary>
public sealed class ElasticMqFixture : IAsyncInitializer, IAsyncDisposable
{
    private const int Port = 9324;
    private IContainer? _container;

    /// <summary>Gets the URL of the SQS endpoint.</summary>
    public string ServiceUrl { get; private set; } = string.Empty;

    /// <summary>
    /// Refuses an endpoint that is Amazon SQS itself. The contract suite creates and deletes queues, so it belongs on a local, disposable
    /// SQS-compatible broker (ElasticMQ, LocalStack) and never on a real account, which the fixture's placeholder credentials could not reach anyway.
    /// </summary>
    /// <param name="url">The endpoint URL.</param>
    public static void EnsureNotAws(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("DARKPEAK_SQS_ENDPOINT must be the http or https URL of a local SQS-compatible broker.");

        if (uri.Host.EndsWith(".amazonaws.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith(".amazonaws.com.cn", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("DARKPEAK_SQS_ENDPOINT points at Amazon SQS. The contract suite creates and deletes queues: use a local ElasticMQ or LocalStack.");
    }

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable("DARKPEAK_SQS_ENDPOINT") is { Length: > 0 } endpoint)
        {
            EnsureNotAws(endpoint);
            ServiceUrl = endpoint;
            return;
        }

        // The native image has no shell, so the wait looks at the port from the outside.
        _container = new ContainerBuilder("softwaremill/elasticmq-native:1.7.1")
            .WithPortBinding(Port, true)
            .WithWaitStrategy(Wait.ForUnixContainer().UntilExternalTcpPortIsAvailable(Port))
            .Build();

        await _container.StartAsync();
        ServiceUrl = $"http://{_container.Hostname}:{_container.GetMappedPublicPort(Port)}";
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
            await _container.DisposeAsync();
    }
}
