using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using DarkPeak.Functional.Messaging.AzureServiceBus.Tests.Fakes;
using Microsoft.Extensions.Time.Testing;

namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

/// <summary>
/// A transport over the fake broker with its log and, optionally, a fake clock. On the fake clock nothing times out, renews or becomes due until the
/// test advances it, so a test states exactly which interval passed; on the real clock the transport's waits are short.
/// </summary>
internal sealed class Rig : IAsyncDisposable
{
    public static readonly DateTimeOffset Start = new(2030, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider? _clock;

    private Rig(FakeServiceBus bus, FakeTimeProvider? clock, CapturingLogger log, ServiceBusTransport transport)
    {
        Bus = bus;
        _clock = clock;
        Log = log;
        Transport = transport;
    }

    public FakeServiceBus Bus { get; }

    public FakeTimeProvider Clock => _clock ?? throw new InvalidOperationException("This rig runs on the real clock.");

    public CapturingLogger Log { get; }

    public ServiceBusTransport Transport { get; }

    public static Rig Create(bool fakeClock = false, Func<ServiceBusTransportOptions, ServiceBusTransportOptions>? configure = null)
    {
        var clock = fakeClock ? new FakeTimeProvider(Start) : null;
        var bus = new FakeServiceBus(clock);
        var log = new CapturingLogger();
        var options = fakeClock
            ? new ServiceBusTransportOptions()
            : new ServiceBusTransportOptions
            {
                ReceiveWaitTime = TimeSpan.FromMilliseconds(200),
                SessionIdleTimeout = TimeSpan.FromMilliseconds(300),
                ShutdownGracePeriod = TimeSpan.FromSeconds(2),
                DeadLetterWaitTime = TimeSpan.FromMilliseconds(100),
            };

        var transport = new ServiceBusTransport(bus.CreateClient(), configure?.Invoke(options) ?? options, log, clock, ownsClient: true);
        return new Rig(bus, clock, log, transport);
    }

    public FakeQueue AddQueue(string name = "q", bool sessions = false, TimeSpan? lockDuration = null, int maxDelivery = 10, bool dedupe = false) =>
        Bus.AddQueue(name, sessions, lockDuration, maxDelivery, dedupe);

    public async Task SendAsync(string queue, string id, string? key = null, TimeSpan? deliverAfter = null, IReadOnlyDictionary<string, string>? headers = null)
    {
        var message = Messages.Outbound(queue, id, key) with { DeliverAfter = deliverAfter, Headers = headers ?? Messages.NoHeaders };
        var sent = await Transport.SendAsync(message, CancellationToken.None);
        if (sent is Failure<Unit, Error>(var error))
            throw new InvalidOperationException($"Sending {id} failed: {error.Code} {error.Message}");
    }

    public async Task<IConsumerHandle> StartAsync(
        string queue, DeliveryProcessor processor, int concurrency = 1, bool ordered = false, int window = 1, string name = "test")
    {
        var endpoint = new ConsumeEndpoint { Queue = queue, Name = name, MaxConcurrency = concurrency, Ordered = ordered, MaxInFlightPerKey = window };
        var started = await Transport.StartConsumingAsync(endpoint, processor, CancellationToken.None);
        return started is Success<IConsumerHandle, Error>(var handle)
            ? handle
            : throw new InvalidOperationException($"The consumer did not start: {((Failure<IConsumerHandle, Error>)started).Error.Message}");
    }

    public ValueTask DisposeAsync() => Transport.DisposeAsync();
}

/// <summary>Builds messages for the tests.</summary>
internal static class Messages
{
    public static readonly IReadOnlyDictionary<string, string> NoHeaders = new Dictionary<string, string>();

    public static OutboundMessage Outbound(string queue, string id, string? orderingKey = null) => new()
    {
        Destination = queue,
        MessageId = id,
        Type = "test.message",
        ContentType = "application/json",
        Body = Encoding.UTF8.GetBytes($$"""{"id":"{{id}}"}"""),
        OrderingKey = orderingKey,
    };
}

/// <summary>Records the deliveries a consumer receives and answers them from a script.</summary>
internal sealed class Recorder
{
    private readonly Func<Delivery, int, CancellationToken, Task<Disposition>> _answer;
    private readonly Channel<Delivery> _arrivals = Channel.CreateUnbounded<Delivery>();
    private readonly ConcurrentQueue<Delivery> _seen = new();
    private int _calls;

    public Recorder(Func<Delivery, int, CancellationToken, Task<Disposition>>? answer = null)
    {
        _answer = answer ?? ((_, _, _) => Task.FromResult<Disposition>(new Acknowledge()));
        Processor = HandleAsync;
    }

    public DeliveryProcessor Processor { get; }

    public IReadOnlyList<Delivery> Seen => [.. _seen];

    /// <summary>Gets the logical ids in the order the processor was entered.</summary>
    public string[] Ids => [.. _seen.Select(delivery => delivery.MessageId)];

    public int Calls => Volatile.Read(ref _calls);

    public async Task<Delivery> NextAsync(TimeSpan? timeout = null)
    {
        using var limit = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
        try
        {
            return await _arrivals.Reader.ReadAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"No delivery within {timeout ?? TimeSpan.FromSeconds(10)}; seen so far: {string.Join(", ", Ids)}.");
        }
    }

    public async Task<bool> ArrivesAsync(TimeSpan within)
    {
        using var limit = new CancellationTokenSource(within);
        try
        {
            await _arrivals.Reader.ReadAsync(limit.Token);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task<Disposition> HandleAsync(Delivery delivery, CancellationToken cancellationToken)
    {
        _seen.Enqueue(delivery);
        var call = Interlocked.Increment(ref _calls);
        _arrivals.Writer.TryWrite(delivery);
        return await _answer(delivery, call, cancellationToken);
    }
}

/// <summary>Runs something that is expected to throw, and hands back what it threw.</summary>
internal static class Capture
{
    /// <summary>Runs <paramref name="action"/> and returns the exception it threw, if any.</summary>
    /// <param name="action">What to run.</param>
    /// <returns>The exception, or <c>null</c> when it ran to completion.</returns>
    public static async Task<Exception?> ThrownAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }
}

/// <summary>Waits for conditions, in real time, and moves a fake clock forward a step at a time while it waits.</summary>
internal static class Eventually
{
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(10);

    /// <summary>Polls until a condition holds, or fails the test after <see cref="Limit"/>.</summary>
    /// <param name="condition">The condition.</param>
    /// <param name="because">What the test was waiting for, for the failure message.</param>
    /// <returns>A task that completes once the condition holds.</returns>
    public static async Task HoldsAsync(Func<bool> condition, string because)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) > Limit)
                throw new TimeoutException($"Gave up waiting: {because}");

            await Task.Delay(5);
        }
    }

    /// <summary>
    /// Moves the fake clock forward by <paramref name="step"/> after <paramref name="step"/> until a condition holds. Each step gives what the clock woke
    /// a moment of real time to run, so that a renewal that falls due is performed before the clock moves on.
    /// </summary>
    /// <param name="clock">The fake clock.</param>
    /// <param name="step">How far to move it each time.</param>
    /// <param name="condition">The condition.</param>
    /// <param name="because">What the test was waiting for, for the failure message.</param>
    /// <param name="maxSteps">The most steps to take.</param>
    /// <returns>A task that completes once the condition holds.</returns>
    public static async Task AdvanceUntilAsync(FakeTimeProvider clock, TimeSpan step, Func<bool> condition, string because, int maxSteps = 400)
    {
        for (var i = 0; i < maxSteps; i++)
        {
            if (condition())
                return;

            clock.Advance(step);
            await Task.Delay(8);
        }

        if (!condition())
            throw new TimeoutException($"Gave up waiting after {maxSteps} steps of {step}: {because}");
    }

    /// <summary>Says whether a condition keeps being false for a while: something that must not happen, in real time.</summary>
    /// <param name="condition">The condition that must stay false.</param>
    /// <param name="duration">How long to watch.</param>
    /// <returns><c>true</c> when the condition became true within <paramref name="duration"/>.</returns>
    public static async Task<bool> HappensAsync(Func<bool> condition, TimeSpan duration)
    {
        var started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < duration)
        {
            if (condition())
                return true;

            await Task.Delay(5);
        }

        return condition();
    }
}
