using System.Net;
using System.Threading.Channels;
using Amazon.Runtime;
using Amazon.SQS;
using DarkPeak.Functional.Messaging.Contracts;
using Microsoft.Extensions.Time.Testing;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

/// <summary>A transport over a <see cref="FakeSqsBroker"/>, with the clock, the logs and the helpers the tests share.</summary>
public sealed class Rig : IAsyncDisposable
{
    private int _queues;
    private readonly List<Script> _scripts = [];
    private readonly List<SqsReplyQueues> _replies = [];

    private Rig(FakeSqsBroker broker, FakeTimeProvider? clock, RecordingLoggerFactory logs, SqsOptions options)
    {
        Broker = broker;
        Clock = clock;
        Logs = logs;
        Options = options;
        Transport = new SqsTransport(broker.Client, options, logs, (TimeProvider?)clock ?? TimeProvider.System);
        Topology = new SqsQueues(broker.Client, options, (TimeProvider?)clock ?? TimeProvider.System, logs.CreateLogger("rig"));
    }

    /// <summary>Gets the fake broker.</summary>
    public FakeSqsBroker Broker { get; }

    /// <summary>Gets the fake clock, or <c>null</c> when the rig runs on the system clock.</summary>
    public FakeTimeProvider? Clock { get; }

    /// <summary>Gets what the transport logged.</summary>
    public RecordingLoggerFactory Logs { get; }

    /// <summary>Gets the options the transport runs with.</summary>
    public SqsOptions Options { get; }

    /// <summary>Gets the transport under test.</summary>
    public SqsTransport Transport { get; }

    internal SqsQueues Topology { get; }

    /// <summary>
    /// Creates a second manager of reply queues over the same broker and clock, as another instance of the application would have: the queues
    /// it opens are live to it alone, and the rig disposes it. A test that drives <c>SweepAsync</c> itself switches the sweep of the background
    /// loop off, so that the two do not run at once.
    /// </summary>
    /// <returns>The manager.</returns>
    internal SqsReplyQueues NewReplyQueues()
    {
        var replies = new SqsReplyQueues(
            new SqsContext(Broker.Client, Options, (TimeProvider?)Clock ?? TimeProvider.System, Logs.CreateLogger("replies"), Topology));

        _replies.Add(replies);
        return replies;
    }

    /// <summary>Creates a rig.</summary>
    /// <param name="configure">Changes the options.</param>
    /// <param name="fakeClock">Runs broker and transport on a fake clock a test moves forward.</param>
    /// <returns>The rig.</returns>
    public static Rig Create(Action<SqsOptions>? configure = null, bool fakeClock = false)
    {
        var clock = fakeClock ? new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero)) : null;
        var options = new SqsOptions { ReceiveWait = TimeSpan.FromSeconds(1), ReplyPollWait = TimeSpan.FromSeconds(1) };
        configure?.Invoke(options);
        return new Rig(new FakeSqsBroker(clock), clock, new RecordingLoggerFactory(), options);
    }

    /// <summary>Names the dead-letter queue of a queue the way the transport does.</summary>
    /// <param name="queue">The queue name.</param>
    /// <returns>The name of its dead-letter queue.</returns>
    public static string DeadLettersOf(string queue) =>
        queue.EndsWith(".fifo", StringComparison.Ordinal) ? queue[..^".fifo".Length] + "-dead-letter.fifo" : queue + "-dead-letter";

    /// <summary>Builds the answer of a processor that wants a message dead-lettered for a failure that retrying cannot fix.</summary>
    /// <param name="message">The error message.</param>
    /// <returns>The disposition.</returns>
    public static DeadLetter Poison(string message = "title is empty") =>
        new("Permanent: ValidationError", new ValidationError { Message = message });

    /// <summary>Builds a service failure whose message carries a queue URL, so that a test can check the URL is not logged.</summary>
    /// <param name="code">The SQS error code.</param>
    /// <param name="status">The HTTP status.</param>
    /// <returns>The exception.</returns>
    public static AmazonSQSException ServiceError(string code, HttpStatusCode status = HttpStatusCode.InternalServerError) =>
        new("The service said something about https://sqs.eu-west-1.amazonaws.com/123456789012/secret-queue", ErrorType.Receiver, code, "request-1", status);

    /// <summary>Gets what the transport logged under one event id.</summary>
    /// <param name="eventId">The event id.</param>
    /// <returns>The entries.</returns>
    public IReadOnlyList<LogEntry> Logged(int eventId) => [.. Logs.Entries.Where(entry => entry.EventId.Id == eventId)];

    /// <summary>Declares a queue (and its dead-letter queue) the way the transport declares them for a consumer, and returns its name.</summary>
    /// <param name="fifo">Whether the queue is a FIFO queue.</param>
    /// <param name="attempts">The delivery attempts of the endpoint, which set the redrive limit.</param>
    /// <returns>The queue name.</returns>
    public string Queue(bool fifo = false, int attempts = 5)
    {
        var name = $"q{Interlocked.Increment(ref _queues)}-{Guid.NewGuid():N}"[..30] + (fifo ? ".fifo" : string.Empty);
        Topology
            .PrepareConsumerAsync(new ConsumeEndpoint { Queue = name, Name = name, Ordered = fifo, MaxDeliveryAttempts = attempts }, CancellationToken.None)
            .GetAwaiter()
            .GetResult();

        return name;
    }

    /// <summary>Builds the endpoint of a consumer.</summary>
    /// <param name="queue">The queue.</param>
    /// <param name="concurrency">The concurrency.</param>
    /// <param name="ordered">Whether the endpoint is ordered.</param>
    /// <param name="window">The window of one key.</param>
    /// <returns>The endpoint.</returns>
    public static ConsumeEndpoint Endpoint(string queue, int concurrency = 1, bool ordered = false, int window = 1) => new()
    {
        Queue = queue,
        Name = queue,
        MaxConcurrency = concurrency,
        Ordered = ordered,
        MaxInFlightPerKey = window,
    };

    /// <summary>Starts a consumer and fails the test when it cannot start.</summary>
    /// <param name="endpoint">The endpoint.</param>
    /// <param name="processor">The processor.</param>
    /// <returns>The consumer handle.</returns>
    public async Task<IConsumerHandle> StartAsync(ConsumeEndpoint endpoint, DeliveryProcessor processor)
    {
        var started = await Transport.StartConsumingAsync(endpoint, processor, CancellationToken.None);
        return started is Success<IConsumerHandle, Error>(var handle)
            ? handle
            : throw new InvalidOperationException($"The consumer did not start: {((Failure<IConsumerHandle, Error>)started).Error}");
    }

    /// <summary>Sends a message and fails the test when it is not accepted.</summary>
    /// <param name="queue">The destination.</param>
    /// <param name="id">The message id.</param>
    /// <param name="orderingKey">The ordering key.</param>
    /// <returns>A task that completes when the message is accepted.</returns>
    public async Task SendAsync(string queue, string id, string? orderingKey = null)
    {
        var sent = await Transport.SendAsync(ContractSupport.Message(queue, id, orderingKey), CancellationToken.None);
        if (sent is Failure<Unit, Error>(var error))
            throw new InvalidOperationException($"Sending {id} failed: {error}");
    }

    /// <summary>Waits until a consumer has a receive in flight, so that what a test does next meets a consumer that is polling.</summary>
    /// <returns>A task that completes when a receive is in flight.</returns>
    public Task PollingAsync() => Poll.UntilAsync(() => Broker.Count("ReceiveMessage") > 0, "the consumer's first receive");

    /// <summary>Creates a processor script the rig releases before it stops the consumers, so that a test need not answer every delivery.</summary>
    /// <param name="honourCancellation">Whether a held delivery ends when its token is cancelled.</param>
    /// <returns>The script.</returns>
    public Script Scripted(bool honourCancellation = true)
    {
        var script = new Script(honourCancellation);
        _scripts.Add(script);
        return script;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var script in _scripts)
            script.Release();

        foreach (var replies in _replies)
            await replies.DisposeAsync();

        await Transport.DisposeAsync();
    }
}

/// <summary>Records the deliveries a consumer receives and answers them from a script.</summary>
public sealed class Recorder
{
    private readonly Func<Delivery, int, CancellationToken, Task<Disposition>> _answer;
    private readonly Channel<Delivery> _arrivals = Channel.CreateUnbounded<Delivery>();
    private readonly List<Delivery> _seen = [];
    private readonly Lock _gate = new();
    private int _calls;

    /// <summary>Initializes a new instance of the <see cref="Recorder"/> class.</summary>
    /// <param name="answer">Called with the delivery and its 1-based call number; acknowledges by default.</param>
    public Recorder(Func<Delivery, int, CancellationToken, Task<Disposition>>? answer = null)
    {
        _answer = answer ?? ((_, _, _) => Task.FromResult<Disposition>(new Acknowledge()));
        Processor = HandleAsync;
    }

    /// <summary>Gets the processor to hand to the transport.</summary>
    public DeliveryProcessor Processor { get; }

    /// <summary>Gets the deliveries seen so far, in the order the processor was invoked.</summary>
    public IReadOnlyList<Delivery> Seen
    {
        get
        {
            lock (_gate)
                return [.. _seen];
        }
    }

    /// <summary>Gets the ids of the deliveries seen so far.</summary>
    public IReadOnlyList<string> Ids => [.. Seen.Select(static delivery => delivery.MessageId)];

    /// <summary>Waits for the next delivery that nobody has read yet.</summary>
    /// <returns>The delivery.</returns>
    public async Task<Delivery> NextAsync()
    {
        using var timeout = new CancellationTokenSource(Poll.Patience);
        try
        {
            return await _arrivals.Reader.ReadAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"No delivery within {Poll.Patience}; {Seen.Count} seen: {string.Join(", ", Ids)}.");
        }
    }

    /// <summary>Waits until at least <paramref name="count"/> deliveries have been seen.</summary>
    /// <param name="count">The number of deliveries.</param>
    /// <returns>A task that completes when they have.</returns>
    public Task SeenAsync(int count) => Poll.UntilAsync(() => Seen.Count >= count, $"{count} deliveries (saw {string.Join(", ", Ids)})");

    /// <summary>Says whether a delivery arrives within a short time.</summary>
    /// <param name="quiet">How long to wait.</param>
    /// <returns><c>true</c> when one arrived.</returns>
    public async Task<bool> ArrivesAsync(TimeSpan? quiet = null)
    {
        using var timeout = new CancellationTokenSource(quiet ?? TimeSpan.FromMilliseconds(400));
        try
        {
            await _arrivals.Reader.ReadAsync(timeout.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<Disposition> HandleAsync(Delivery delivery, CancellationToken cancellationToken)
    {
        lock (_gate)
            _seen.Add(delivery);

        var call = Interlocked.Increment(ref _calls);
        _arrivals.Writer.TryWrite(delivery);
        return await _answer(delivery, call, cancellationToken);
    }
}
