using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsRegistrationShould
{
    private sealed class Builder(IServiceCollection services) : IMessagingBuilder
    {
        public IServiceCollection Services { get; } = services;
    }

    private static T Thrown<T>(Action action)
        where T : Exception
    {
        try
        {
            action();
        }
        catch (T exception)
        {
            return exception;
        }

        throw new InvalidOperationException($"{typeof(T).Name} was not thrown.");
    }

    private static async Task<IReplyChannel> OpenAsync(IRequestReplyTransport transport)
    {
        var opened = await transport.OpenReplyChannelAsync(new Recorder().Processor, CancellationToken.None);
        return opened is Success<IReplyChannel, Error>(var channel)
            ? channel
            : throw new InvalidOperationException($"The reply channel did not open: {((Failure<IReplyChannel, Error>)opened).Error}");
    }

    [Test]
    public async Task Register_one_singleton_transport_as_all_three_interfaces()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new FakeSqsBroker().Client);

        var builder = new Builder(services);
        var chained = builder.UseAmazonSqs();
        await using var provider = services.BuildServiceProvider();

        var transport = provider.GetRequiredService<SqsTransport>();
        await Assert.That(chained).IsSameReferenceAs(builder);
        await Assert.That(provider.GetRequiredService<IMessageTransport>()).IsSameReferenceAs(transport);
        await Assert.That(provider.GetRequiredService<IRequestReplyTransport>()).IsSameReferenceAs(transport);
        await Assert.That(provider.GetRequiredService<IDeadLetterTransport>()).IsSameReferenceAs(transport);
        await Assert.That(provider.GetRequiredService<SqsTransport>()).IsSameReferenceAs(transport);
        await Assert.That(transport.System).IsEqualTo("aws_sqs");
    }

    [Test]
    public async Task Create_nothing_until_the_transport_is_first_resolved()
    {
        var services = new ServiceCollection();
        var created = 0;
        var broker = new FakeSqsBroker();

        new Builder(services).UseAmazonSqs(_ =>
        {
            Interlocked.Increment(ref created);
            return broker.Client;
        });

        await using var provider = services.BuildServiceProvider();
        await Assert.That(created).IsEqualTo(0);

        provider.GetRequiredService<IMessageTransport>();
        provider.GetRequiredService<IRequestReplyTransport>();
        provider.GetRequiredService<IDeadLetterTransport>();

        await Assert.That(created).IsEqualTo(1);
    }

    [Test]
    public async Task Use_the_client_in_the_container_and_leave_its_disposal_to_the_container()
    {
        var broker = new FakeSqsBroker();
        var services = new ServiceCollection();
        services.AddSingleton(broker.Client);
        new Builder(services).UseAmazonSqs();

        var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<SqsTransport>();
        await Assert.That(transport.Client).IsSameReferenceAs(broker.Client);
        await Assert.That(transport.OwnsClient).IsFalse();

        await provider.DisposeAsync();

        await Assert.That(broker.ClientDisposed).IsFalse();
    }

    [Test]
    public async Task Prefer_a_client_given_to_it_over_the_one_in_the_container_and_never_dispose_it()
    {
        var registered = new FakeSqsBroker();
        var given = new FakeSqsBroker();
        var services = new ServiceCollection();
        services.AddSingleton(registered.Client);
        new Builder(services).UseAmazonSqs(given.Client);

        var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<SqsTransport>();
        await Assert.That(transport.Client).IsSameReferenceAs(given.Client);
        await Assert.That(transport.OwnsClient).IsFalse();

        await provider.DisposeAsync();

        await Assert.That(given.ClientDisposed).IsFalse();
        await Assert.That(registered.ClientDisposed).IsFalse();
    }

    [Test]
    public async Task Prefer_a_client_from_a_factory_over_the_one_in_the_container_and_never_dispose_it()
    {
        var registered = new FakeSqsBroker();
        var made = new FakeSqsBroker();
        var services = new ServiceCollection();
        services.AddSingleton(registered.Client);
        services.AddSingleton("the factory sees the container");
        IServiceProvider? seen = null;
        new Builder(services).UseAmazonSqs(sp =>
        {
            seen = sp;
            return made.Client;
        });

        var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<SqsTransport>();
        await Assert.That(transport.Client).IsSameReferenceAs(made.Client);
        await Assert.That(transport.OwnsClient).IsFalse();
        await Assert.That(seen).IsNotNull();

        await provider.DisposeAsync();

        await Assert.That(made.ClientDisposed).IsFalse();
    }

    [Test]
    [Arguments("http://localhost:9324", "eu-west-1", "http://localhost:9324", "eu-west-1")]
    [Arguments("http://localhost:9324", null, "http://localhost:9324", "us-east-1")]
    [Arguments(null, "eu-west-2", null, "eu-west-2")]
    public async Task Create_and_own_a_client_for_the_endpoint_or_region_when_there_is_none(
        string? serviceUrl, string? region, string? expectedUrl, string expectedRegion)
    {
        var services = new ServiceCollection();
        new Builder(services).UseAmazonSqs(options =>
        {
            options.ServiceUrl = serviceUrl;
            options.Region = region;
        });

        await using var provider = services.BuildServiceProvider();
        var transport = provider.GetRequiredService<SqsTransport>();

        await Assert.That(transport.OwnsClient).IsTrue();
        var client = (AmazonSQSClient)transport.Client;
        if (expectedUrl is null)
        {
            await Assert.That(client.Config.RegionEndpoint.SystemName).IsEqualTo(expectedRegion);
        }
        else
        {
            await Assert.That(client.Config.ServiceURL.TrimEnd('/')).IsEqualTo(expectedUrl);
            await Assert.That(client.Config.AuthenticationRegion).IsEqualTo(expectedRegion);
        }
    }

    [Test]
    public async Task Refuse_options_that_are_invalid_when_registering_and_name_the_setting()
    {
        var services = new ServiceCollection();
        var builder = new Builder(services);

        var invalid = Thrown<ArgumentException>(() => builder.UseAmazonSqs(options => options.VisibilityTimeout = TimeSpan.FromMilliseconds(1)));
        var withClient = Thrown<ArgumentException>(() => builder.UseAmazonSqs(new FakeSqsBroker().Client, options => options.ReceiveWait = TimeSpan.Zero));
        var withFactory = Thrown<ArgumentException>(() => builder.UseAmazonSqs(_ => new FakeSqsBroker().Client, options => options.DeadLetterQueueSuffix = string.Empty));

        await Assert.That(invalid.ParamName).IsEqualTo("configure");
        await Assert.That(invalid.Message).Contains(nameof(SqsOptions.VisibilityTimeout));
        await Assert.That(withClient.Message).Contains(nameof(SqsOptions.ReceiveWait));
        await Assert.That(withFactory.Message).Contains(nameof(SqsOptions.DeadLetterQueueSuffix));
        await Assert.That(services.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Refuse_a_missing_builder_client_or_factory()
    {
        var builder = new Builder(new ServiceCollection());

        await Assert.That(() => AmazonSqsMessagingBuilderExtensions.UseAmazonSqs(null!)).Throws<ArgumentNullException>();
        await Assert.That(() => builder.UseAmazonSqs((IAmazonSQS)null!)).Throws<ArgumentNullException>();
        await Assert.That(() => builder.UseAmazonSqs((Func<IServiceProvider, IAmazonSQS>)null!)).Throws<ArgumentNullException>();
    }

    [Test]
    public async Task Take_the_options_the_caller_configured_and_the_clock_and_logger_of_the_container()
    {
        var clock = new FakeTimeProvider(new DateTimeOffset(2026, 3, 1, 12, 0, 0, TimeSpan.Zero));
        var logs = new RecordingLoggerFactory();
        var broker = new FakeSqsBroker(clock);
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(clock);
        services.AddSingleton<ILoggerFactory>(logs);
        services.AddSingleton(broker.Client);
        new Builder(services).UseAmazonSqs(options => options.ReplyQueuePrefix = "configured-");

        await using var provider = services.BuildServiceProvider();
        var channel = await OpenAsync(provider.GetRequiredService<IRequestReplyTransport>());

        var name = channel.Address.Destination;
        await Assert.That(name.StartsWith("configured-", StringComparison.Ordinal)).IsTrue();
        await Assert.That(broker.Tags(name)["darkpeak-heartbeat"]).IsEqualTo(clock.GetUtcNow().ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        var logged = logs.Entries.Single(static entry => entry.EventId.Id == 715);
        await Assert.That(logged.Category).IsEqualTo("DarkPeak.Functional.Messaging.AmazonSqs");
        await Assert.That(logged.Message).Contains(name);
    }

    [Test]
    public async Task Add_the_system_clock_without_replacing_one_that_is_registered_and_work_without_a_logger_factory()
    {
        var plain = new ServiceCollection();
        plain.AddSingleton(new FakeSqsBroker().Client);
        new Builder(plain).UseAmazonSqs();

        var clock = new FakeTimeProvider();
        var registered = new ServiceCollection();
        registered.AddSingleton<TimeProvider>(clock);
        registered.AddSingleton(new FakeSqsBroker().Client);
        new Builder(registered).UseAmazonSqs();

        await using var plainProvider = plain.BuildServiceProvider();
        await using var registeredProvider = registered.BuildServiceProvider();
        await using var channel = await OpenAsync(plainProvider.GetRequiredService<IRequestReplyTransport>());

        await Assert.That(plainProvider.GetRequiredService<TimeProvider>()).IsSameReferenceAs(TimeProvider.System);
        await Assert.That(registeredProvider.GetRequiredService<TimeProvider>()).IsSameReferenceAs(clock);
        await Assert.That(registeredProvider.GetServices<TimeProvider>().Count()).IsEqualTo(1);
    }

    [Test]
    public async Task Close_the_reply_channels_when_the_container_is_disposed()
    {
        var broker = new FakeSqsBroker();
        var services = new ServiceCollection();
        services.AddSingleton(broker.Client);
        new Builder(services).UseAmazonSqs();
        var provider = services.BuildServiceProvider();
        var channel = await OpenAsync(provider.GetRequiredService<IRequestReplyTransport>());
        await Assert.That(broker.Exists(channel.Address.Destination)).IsTrue();

        await provider.DisposeAsync();

        await Assert.That(broker.QueueNames).IsEmpty();
    }

    [Test]
    public async Task Never_dispose_the_client_it_is_given_and_always_dispose_the_one_it_made_itself()
    {
        var given = new FakeSqsBroker();
        var made = new FakeSqsBroker();
        var borrowing = new SqsTransport(given.Client);
        var owning = new SqsTransport(made.Client, null, null, null, ownsClient: true);

        await borrowing.DisposeAsync();
        await borrowing.DisposeAsync();
        await owning.DisposeAsync();
        await owning.DisposeAsync();

        await Assert.That(given.ClientDisposed).IsFalse();
        await Assert.That(made.ClientDisposed).IsTrue();
    }

    [Test]
    public async Task Refuse_a_missing_client_and_options_that_are_invalid_when_constructed()
    {
        var broker = new FakeSqsBroker();

        await Assert.That(() => new SqsTransport(null!)).Throws<ArgumentNullException>();
        var invalid = Thrown<ArgumentException>(() => new SqsTransport(broker.Client, new SqsOptions { ReplyConcurrency = 0 }));

        await Assert.That(invalid.ParamName).IsEqualTo("options");
        await Assert.That(invalid.Message).Contains(nameof(SqsOptions.ReplyConcurrency));
        await using var defaults = new SqsTransport(broker.Client);
        await Assert.That(defaults.System).IsEqualTo("aws_sqs");
    }
}
