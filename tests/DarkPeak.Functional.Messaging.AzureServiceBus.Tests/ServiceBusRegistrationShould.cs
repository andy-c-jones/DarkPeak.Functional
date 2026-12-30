using Azure.Core;
using Azure.Messaging.ServiceBus;
using DarkPeak.Functional.Messaging.AzureServiceBus.Tests.Fakes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

public sealed class ServiceBusRegistrationShould
{
    // Nothing reaches the network: a Service Bus client connects when it is first used.
    private const string ConnectionString = "Endpoint=sb://registration.test.invalid/;SharedAccessKeyName=key;SharedAccessKey=c2VjcmV0";

    [Test]
    public async Task Register_one_transport_for_the_transport_and_for_each_of_the_three_roles()
    {
        var bus = new FakeServiceBus();
        await using var provider = Build(builder => builder.UseAzureServiceBus(bus.CreateClient()));

        var transport = provider.GetRequiredService<ServiceBusTransport>();

        await Assert.That(ReferenceEquals(provider.GetRequiredService<IMessageTransport>(), transport)).IsTrue();
        await Assert.That(ReferenceEquals(provider.GetRequiredService<IRequestReplyTransport>(), transport)).IsTrue();
        await Assert.That(ReferenceEquals(provider.GetRequiredService<IDeadLetterTransport>(), transport)).IsTrue();
        await Assert.That(ReferenceEquals(provider.GetRequiredService<ServiceBusTransport>(), transport)).IsTrue();
        await Assert.That(transport.System).IsEqualTo("servicebus");
    }

    [Test]
    public async Task Apply_the_options_the_caller_changes_and_defaults_the_rest()
    {
        var bus = new FakeServiceBus();
        bus.AddQueue("replies", requiresSession: true);
        await using var configured = Build(builder => builder.UseAzureServiceBus(bus.CreateClient(), options => options with { ReplyQueue = "replies" }));
        await using var plain = Build(builder => builder.UseAzureServiceBus(bus.CreateClient()));

        var opened = await configured.GetRequiredService<IRequestReplyTransport>().OpenReplyChannelAsync(new Recorder().Processor, CancellationToken.None);
        var refused = await plain.GetRequiredService<IRequestReplyTransport>().OpenReplyChannelAsync(new Recorder().Processor, CancellationToken.None);

        await Assert.That(opened is Success<IReplyChannel, Error>).IsTrue();
        await Assert.That(((Failure<IReplyChannel, Error>)refused).Error.Code).IsEqualTo("REPLY_QUEUE_NOT_CONFIGURED");
        await ((Success<IReplyChannel, Error>)opened).Value.DisposeAsync();
    }

    [Test]
    public async Task Log_through_the_logger_of_its_category()
    {
        var log = new CapturingLogger();
        var factory = new RecordingLoggerFactory(log);
        var bus = new FakeServiceBus();
        bus.AddQueue("q");
        await using var provider = Build(builder => builder.UseAzureServiceBus(bus.CreateClient()), services => services.AddSingleton<ILoggerFactory>(factory));

        var started = await provider.GetRequiredService<IMessageTransport>().StartConsumingAsync(
            new ConsumeEndpoint { Queue = "q", Name = "registered" }, new Recorder().Processor, CancellationToken.None);
        await ((Success<IConsumerHandle, Error>)started).Value.StopAsync(CancellationToken.None);

        await Assert.That(factory.Categories.Single()).IsEqualTo("DarkPeak.Functional.Messaging.AzureServiceBus");
        await Assert.That(factory.Categories.Single()).IsEqualTo(ServiceBusMessagingBuilderExtensions.LoggerCategory);
        await Assert.That(log.With(401).Length).IsEqualTo(1);
    }

    [Test]
    public async Task Use_the_clock_of_the_container_and_the_system_clock_when_there_is_none()
    {
        var clock = new FakeTimeProvider();
        var bus = new FakeServiceBus(clock);
        await using var withClock = Build(builder => builder.UseAzureServiceBus(bus.CreateClient()), services => services.AddSingleton<TimeProvider>(clock));
        await using var without = Build(builder => builder.UseAzureServiceBus(bus.CreateClient()));

        await Assert.That(ReferenceEquals(withClock.GetRequiredService<TimeProvider>(), clock)).IsTrue();
        await Assert.That(ReferenceEquals(without.GetRequiredService<TimeProvider>(), TimeProvider.System)).IsTrue();
    }

    [Test]
    public async Task Ask_a_client_factory_once_and_only_when_the_transport_is_first_needed_and_leave_the_client_to_its_owner()
    {
        var bus = new FakeServiceBus();
        var calls = 0;
        Marker? seen = null;
        var provider = Build(
            builder => builder.UseAzureServiceBus(services =>
            {
                Interlocked.Increment(ref calls);
                seen = services.GetService<Marker>();
                return bus.CreateClient();
            }),
            services => services.AddSingleton<Marker>());

        await Assert.That(calls).IsEqualTo(0);
        var first = provider.GetRequiredService<IMessageTransport>();
        var second = provider.GetRequiredService<IDeadLetterTransport>();
        await Assert.That(calls).IsEqualTo(1);
        await Assert.That(seen).IsNotNull();
        await Assert.That(ReferenceEquals(first, second)).IsTrue();

        await provider.DisposeAsync();

        await Assert.That(bus.ClientsDisposed).IsEqualTo(0);
    }

    [Test]
    public async Task Dispose_the_transport_with_the_container_and_stop_its_consumers()
    {
        var bus = new FakeServiceBus();
        bus.AddQueue("q");
        var provider = Build(builder => builder.UseAzureServiceBus(bus.CreateClient()));
        var started = await provider.GetRequiredService<IMessageTransport>().StartConsumingAsync(
            new ConsumeEndpoint { Queue = "q", Name = "registered" }, new Recorder().Processor, CancellationToken.None);
        var consumer = ((Success<IConsumerHandle, Error>)started).Value;

        await provider.DisposeAsync();

        await Assert.That(consumer.Status.State).IsEqualTo(ConsumerState.Stopped);
        await Assert.That(bus.SendersClosed).IsEqualTo(0);
    }

    [Test]
    public async Task Create_its_own_client_from_a_connection_string_or_a_credential_without_reaching_the_network()
    {
        await using var fromConnectionString = Build(builder => builder.UseAzureServiceBus(ConnectionString, options => options with { ClientOptions = new ServiceBusClientOptions() }));
        await using var fromCredential = Build(builder => builder.UseAzureServiceBus("registration.test.invalid", new UnusedCredential()));

        var first = fromConnectionString.GetRequiredService<IMessageTransport>();
        var second = fromCredential.GetRequiredService<IMessageTransport>();

        await Assert.That(first is ServiceBusTransport).IsTrue();
        await Assert.That(second is ServiceBusTransport).IsTrue();
    }

    [Test]
    public async Task Return_the_builder_so_that_registrations_chain()
    {
        var builder = new TestBuilder();

        var returned = builder.UseAzureServiceBus(new FakeServiceBus().CreateClient());

        await Assert.That(ReferenceEquals(returned, builder)).IsTrue();
    }

    [Test]
    public async Task Refuse_a_missing_builder_client_credential_or_name()
    {
        var builder = new TestBuilder();
        var client = new FakeServiceBus().CreateClient();

        await Assert.That(await Capture.ThrownAsync(() => Task.FromResult(((IMessagingBuilder)null!).UseAzureServiceBus(client))) is ArgumentNullException).IsTrue();
        await Assert.That(await Capture.ThrownAsync(() => Task.FromResult(builder.UseAzureServiceBus((ServiceBusClient)null!))) is ArgumentNullException).IsTrue();
        await Assert.That(await Capture.ThrownAsync(() => Task.FromResult(builder.UseAzureServiceBus((Func<IServiceProvider, ServiceBusClient>)null!))) is ArgumentNullException).IsTrue();
        await Assert.That(await Capture.ThrownAsync(() => Task.FromResult(builder.UseAzureServiceBus("registration.test.invalid", (TokenCredential)null!))) is ArgumentNullException).IsTrue();
        await Assert.That(await Capture.ThrownAsync(() => Task.FromResult(builder.UseAzureServiceBus(" "))) is ArgumentException).IsTrue();
        await Assert.That(await Capture.ThrownAsync(() => Task.FromResult(builder.UseAzureServiceBus(" ", new UnusedCredential()))) is ArgumentException).IsTrue();
        await Assert.That(builder.Services.Count).IsEqualTo(0);
    }

    [Test]
    [Arguments("MaxLockRenewalDuration")]
    [Arguments("ReceiveWaitTime")]
    [Arguments("SessionIdleTimeout")]
    [Arguments("ShutdownGracePeriod")]
    [Arguments("DeadLetterWaitTime")]
    public async Task Refuse_an_option_that_is_not_greater_than_zero_when_the_transport_is_first_needed(string option)
    {
        var bus = new FakeServiceBus();
        await using var provider = Build(builder => builder.UseAzureServiceBus(bus.CreateClient(), options => option switch
        {
            "MaxLockRenewalDuration" => options with { MaxLockRenewalDuration = TimeSpan.Zero },
            "ReceiveWaitTime" => options with { ReceiveWaitTime = TimeSpan.Zero },
            "SessionIdleTimeout" => options with { SessionIdleTimeout = TimeSpan.FromSeconds(-1) },
            "ShutdownGracePeriod" => options with { ShutdownGracePeriod = TimeSpan.Zero },
            _ => options with { DeadLetterWaitTime = TimeSpan.Zero },
        }));

        var thrown = await Capture.ThrownAsync(() => Task.FromResult(provider.GetRequiredService<IMessageTransport>()));

        await Assert.That(thrown is ArgumentOutOfRangeException { ParamName: not null } range && range.ParamName == option).IsTrue();
    }

    [Test]
    public async Task Refuse_a_blank_reply_queue_a_negative_prefetch_and_options_that_are_null()
    {
        var bus = new FakeServiceBus();
        await using var blank = Build(builder => builder.UseAzureServiceBus(bus.CreateClient(), options => options with { ReplyQueue = " " }));
        await using var prefetch = Build(builder => builder.UseAzureServiceBus(bus.CreateClient(), options => options with { PrefetchCount = -1 }));
        await using var nothing = Build(builder => builder.UseAzureServiceBus(bus.CreateClient(), _ => null!));

        await Assert.That(await Capture.ThrownAsync(() => Task.FromResult(blank.GetRequiredService<IMessageTransport>())) is ArgumentException).IsTrue();
        await Assert.That(await Capture.ThrownAsync(() => Task.FromResult(prefetch.GetRequiredService<IMessageTransport>())) is ArgumentOutOfRangeException).IsTrue();
        await Assert.That(await Capture.ThrownAsync(() => Task.FromResult(nothing.GetRequiredService<IMessageTransport>())) is ArgumentNullException).IsTrue();
    }

    private static ServiceProvider Build(Action<IMessagingBuilder> register, Action<IServiceCollection>? services = null)
    {
        var builder = new TestBuilder();
        services?.Invoke(builder.Services);
        register(builder);
        return builder.Services.BuildServiceProvider();
    }

    private sealed class TestBuilder : IMessagingBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();
    }

    private sealed class Marker;

    private sealed class RecordingLoggerFactory(ILogger logger) : ILoggerFactory
    {
        private readonly List<string> _categories = [];

        public IReadOnlyList<string> Categories
        {
            get
            {
                lock (_categories)
                    return [.. _categories];
            }
        }

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public ILogger CreateLogger(string categoryName)
        {
            lock (_categories)
                _categories.Add(categoryName);

            return logger;
        }

        public void Dispose()
        {
        }
    }

    private sealed class UnusedCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The registration must not ask for a token.");

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The registration must not ask for a token.");
    }
}
