using System.Diagnostics;
using DarkPeak.Functional.Messaging.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Tests;

/// <summary>Fails sends on demand and otherwise delegates to the in-memory transport, so a test can break the broker without a broker.</summary>
public sealed class FlakyTransport(InMemoryTransport inner) : IMessageTransport
{
    private int _attempts;

    public Func<OutboundMessage, int, Error?> Fault { get; set; } = static (_, _) => null;

    public int Attempts => Volatile.Read(ref _attempts);

    public string System => inner.System;

    public Task<Result<Unit, Error>> SendAsync(OutboundMessage message, CancellationToken cancellationToken)
    {
        var attempt = Interlocked.Increment(ref _attempts);
        return Fault(message, attempt) is { } fault
            ? Task.FromResult(Result.Failure<Unit, Error>(fault))
            : inner.SendAsync(message, cancellationToken);
    }

    public Task<Result<IConsumerHandle, Error>> StartConsumingAsync(
        ConsumeEndpoint endpoint, DeliveryProcessor process, CancellationToken cancellationToken) =>
        inner.StartConsumingAsync(endpoint, process, cancellationToken);
}

/// <summary>Loses the lease on the first completion, the way a dispatcher that stalled past its lease would.</summary>
public sealed class LeaseLosingStore(InMemoryOutboxStore inner) : IOutboxStore
{
    private int _completions;

    public Task<Result<IReadOnlyList<OutboxClaim>, Error>> ClaimAsync(int max, TimeSpan lease, CancellationToken cancellationToken) =>
        inner.ClaimAsync(max, lease, cancellationToken);

    public Task<Result<Unit, Error>> CompleteAsync(string id, Guid leaseToken, CancellationToken cancellationToken) =>
        Interlocked.Increment(ref _completions) == 1
            ? Task.FromResult(Result.Failure<Unit, Error>(OutboxStoreErrors.LeaseLost(id)))
            : inner.CompleteAsync(id, leaseToken, cancellationToken);

    public Task<Result<Unit, Error>> RescheduleAsync(string id, Guid leaseToken, TimeSpan delay, Error cause, CancellationToken cancellationToken) =>
        inner.RescheduleAsync(id, leaseToken, delay, cause, cancellationToken);

    public Task<Result<Unit, Error>> ParkAsync(string id, Guid leaseToken, Error cause, CancellationToken cancellationToken) =>
        inner.ParkAsync(id, leaseToken, cause, cancellationToken);

    public Task<Result<int, Error>> PurgeAsync(TimeSpan olderThan, CancellationToken cancellationToken) =>
        inner.PurgeAsync(olderThan, cancellationToken);
}

public sealed class OutboxDispatcherShould
{
    /// <summary>Refuses every verdict on a failed send, and every purge, as a store would that lost its lease or its connection.</summary>
    private sealed class RefusingStore(InMemoryOutboxStore inner) : IOutboxStore
    {
        public Task<Result<IReadOnlyList<OutboxClaim>, Error>> ClaimAsync(int max, TimeSpan lease, CancellationToken cancellationToken) =>
            inner.ClaimAsync(max, lease, cancellationToken);

        public Task<Result<Unit, Error>> CompleteAsync(string id, Guid leaseToken, CancellationToken cancellationToken) =>
            inner.CompleteAsync(id, leaseToken, cancellationToken);

        public Task<Result<Unit, Error>> RescheduleAsync(string id, Guid leaseToken, TimeSpan delay, Error cause, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Failure<Unit, Error>(OutboxStoreErrors.LeaseLost(id)));

        public Task<Result<Unit, Error>> ParkAsync(string id, Guid leaseToken, Error cause, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Failure<Unit, Error>(OutboxStoreErrors.LeaseLost(id)));

        public Task<Result<int, Error>> PurgeAsync(TimeSpan olderThan, CancellationToken cancellationToken) =>
            Task.FromResult(Result.Failure<int, Error>(new ExternalServiceError { Message = "the store is gone" }));
    }

    private static async Task<(MessagingTestHost Host, FlakyTransport Transport, InMemoryOutboxStore Store)> StartRefusingAsync(Recorder recorder)
    {
        var host = await MessagingTestHost.StartAsync(
            builder =>
            {
                builder.UseInMemoryOutbox();
                builder.Services.AddSingleton<IMessageTransport>(sp => new FlakyTransport(sp.GetRequiredService<InMemoryTransport>()));
                builder.Services.AddSingleton<IOutboxStore>(sp => new RefusingStore(sp.GetRequiredService<InMemoryOutboxStore>()));
                builder.AddOutboxDispatcher(o => o with { PollInterval = TimeSpan.FromMilliseconds(10), LeaseDuration = TimeSpan.FromMinutes(5) });
            },
            services => services.AddSingleton(recorder));

        return (host, (FlakyTransport)host.Services.GetRequiredService<IMessageTransport>(), host.Services.GetRequiredService<InMemoryOutboxStore>());
    }

    [Test]
    public async Task Not_say_an_entry_was_rescheduled_when_the_store_refused_the_verdict()
    {
        var recorder = new Recorder();
        var (host, transport, store) = await StartRefusingAsync(recorder);
        await using var running = host;
        transport.Fault = (_, _) => new PublishError { Message = "broker down" };

        store.Add(Entry("a"));
        await recorder.SettleAsync(TimeSpan.FromMilliseconds(400));

        await Assert.That(host.Logs.Entries.Any(entry => entry.EventId == 225 && entry.Message.Contains("reschedule"))).IsTrue();
        await Assert.That(host.Logs.Entries.Any(entry => entry.EventId == 218)).IsFalse();
    }

    [Test]
    public async Task Not_say_an_entry_was_parked_when_the_store_refused_the_verdict()
    {
        var recorder = new Recorder();
        var (host, transport, store) = await StartRefusingAsync(recorder);
        await using var running = host;
        transport.Fault = (_, _) => new PublishError { Message = "message too large" }.AsPermanent();

        store.Add(Entry("a"));
        await recorder.SettleAsync(TimeSpan.FromMilliseconds(400));

        await Assert.That(host.Logs.Entries.Any(entry => entry.EventId == 225 && entry.Message.Contains("park"))).IsTrue();
        await Assert.That(host.Logs.Entries.Any(entry => entry.EventId == 219)).IsFalse();
        await Assert.That(store.Parked).IsEmpty();
    }

    [Test]
    public async Task Report_a_purge_the_store_refused()
    {
        var (host, _, _) = await StartRefusingAsync(new Recorder());
        await using var running = host;
        var dispatcher = host.Services.GetServices<Microsoft.Extensions.Hosting.IHostedService>().OfType<OutboxDispatcher>().Single();

        await dispatcher.PurgeAsync(CancellationToken.None);

        await Assert.That(host.Logs.Entries.Count(entry => entry.EventId == 225 && entry.Message.Contains("purge"))).IsEqualTo(1);
    }

    private static OutboxEntry Entry(string id, string? key = null) => new()
    {
        Id = id,
        Destination = "orders",
        ContentType = "application/json",
        Body = System.Text.Encoding.UTF8.GetBytes($$"""{"Id":"{{id}}"}"""),
        OrderingKey = key,
    };

    private static async Task<(MessagingTestHost Host, FlakyTransport Transport, InMemoryOutboxStore Store, List<string> MessageIds)> StartAsync(
        Recorder recorder,
        Func<OutboxOptions, OutboxOptions>? options = null,
        bool loseLease = false)
    {
        var messageIds = new List<string>();
        var script = new Script<OrderPlaced>
        {
            Handle = (_, context, _) =>
            {
                lock (messageIds)
                    messageIds.Add(context.MessageId);

                return Task.FromResult(Script<OrderPlaced>.Ok);
            },
        };

        var host = await MessagingTestHost.StartAsync(
            builder =>
            {
                builder.UseInMemoryOutbox();
                builder.Services.AddSingleton<IMessageTransport>(sp => new FlakyTransport(sp.GetRequiredService<InMemoryTransport>()));
                if (loseLease)
                    builder.Services.AddSingleton<IOutboxStore>(sp => new LeaseLosingStore(sp.GetRequiredService<InMemoryOutboxStore>()));

                builder
                    .AddOutboxDispatcher(o => (options?.Invoke(o) ?? o) with
                    {
                        PollInterval = TimeSpan.FromMilliseconds(10),
                        Backoff = _ => TimeSpan.FromMilliseconds(30),
                    })
                    .AddConsumer<OrderPlaced, ScriptedHandler<OrderPlaced>>(o => o with
                    {
                        Queue = "orders",
                        RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5),
                        ShutdownGracePeriod = TimeSpan.FromSeconds(1),
                    });
            },
            services => services.AddSingleton(script).AddSingleton(recorder));

        // The last registration of IMessageTransport is the flaky one, which wraps the in-memory transport.
        return (host, (FlakyTransport)host.Services.GetRequiredService<IMessageTransport>(), host.Services.GetRequiredService<InMemoryOutboxStore>(), messageIds);
    }

    [Test]
    public async Task Send_a_staged_entry_and_mark_it_dispatched()
    {
        var recorder = new Recorder();
        var (host, _, store, ids) = await StartAsync(recorder);
        await using var running = host;

        store.Add(Entry("a"));
        await recorder.WaitForAsync(1);
        await recorder.SettleAsync();

        await Assert.That(ids).IsEquivalentTo(["a"]);
        await Assert.That(store.Pending).IsEqualTo(0);
        await Assert.That(store.Parked).IsEmpty();
    }

    [Test]
    public async Task Retry_a_failed_send_after_the_backoff_under_the_same_message_id()
    {
        var recorder = new Recorder();
        var (host, transport, store, ids) = await StartAsync(recorder);
        await using var running = host;
        transport.Fault = (_, attempt) => attempt <= 2 ? new PublishError { Message = "broker down" } : null;

        store.Add(Entry("a"));
        await recorder.WaitForAsync(1);
        await recorder.SettleAsync();

        await Assert.That(transport.Attempts).IsEqualTo(3);
        await Assert.That(ids).IsEquivalentTo(["a"]);
        await Assert.That(store.Pending).IsEqualTo(0);
    }

    [Test]
    public async Task Park_an_entry_whose_failure_can_never_succeed_without_sending_it_again()
    {
        var recorder = new Recorder();
        var (host, transport, store, ids) = await StartAsync(recorder);
        await using var running = host;
        transport.Fault = (_, _) => new PublishError { Message = "message too large" }.AsPermanent();

        store.Add(Entry("a"));
        await recorder.SettleAsync(TimeSpan.FromMilliseconds(500));

        await Assert.That(store.Parked).IsEquivalentTo(["a"]);
        await Assert.That(transport.Attempts).IsEqualTo(1);
        await Assert.That(ids).IsEmpty();
    }

    [Test]
    public async Task Park_an_entry_after_the_maximum_number_of_attempts()
    {
        var recorder = new Recorder();
        var (host, transport, store, _) = await StartAsync(recorder, o => o with { MaxAttempts = 3 });
        await using var running = host;
        transport.Fault = (_, _) => new PublishError { Message = "broker down" };

        store.Add(Entry("a"));
        await recorder.SettleAsync(TimeSpan.FromMilliseconds(800));

        await Assert.That(store.Parked).IsEquivalentTo(["a"]);
        await Assert.That(transport.Attempts).IsEqualTo(3);
    }

    [Test]
    public async Task Never_send_a_later_entry_of_a_key_before_an_earlier_one_that_failed()
    {
        var recorder = new Recorder();
        var (host, transport, store, ids) = await StartAsync(recorder);
        await using var running = host;
        transport.Fault = (message, attempt) => attempt == 1 ? new PublishError { Message = "broker down" } : null;

        store.Add(Entry("a1", "K"));
        store.Add(Entry("a2", "K"));
        await recorder.WaitForAsync(2);

        await Assert.That(ids.SequenceEqual(["a1", "a2"])).IsTrue();
    }

    [Test]
    public async Task Carry_on_and_send_again_when_the_lease_was_lost_before_the_entry_was_marked_as_sent()
    {
        var recorder = new Recorder();
        var (host, _, store, ids) = await StartAsync(recorder, o => o with { LeaseDuration = TimeSpan.FromMilliseconds(150) }, loseLease: true);
        await using var running = host;

        store.Add(Entry("a"));
        store.Add(Entry("b"));
        await recorder.WaitForAsync(3);
        await recorder.SettleAsync();

        // At least once: the entry whose completion was refused goes out again under the same id, and the dispatcher does not stop.
        await Assert.That(ids.Count(id => id == "a")).IsEqualTo(2);
        await Assert.That(ids.Count(id => id == "b")).IsEqualTo(1);
        await Assert.That(store.Pending).IsEqualTo(0);
        await Assert.That(host.Logs.Entries.Any(entry => entry.EventId == 225)).IsTrue();
    }

    [Test]
    public async Task Report_a_dispatch_only_once_the_store_confirmed_the_completion_even_when_the_entry_goes_out_twice()
    {
        var recorder = new Recorder();
        var (host, _, store, ids) = await StartAsync(recorder, o => o with { LeaseDuration = TimeSpan.FromMilliseconds(150) }, loseLease: true);
        await using var running = host;

        store.Add(Entry("a"));
        await recorder.SettleAsync(TimeSpan.FromMilliseconds(600));
        await Assert.That(ids.Count(id => id == "a")).IsEqualTo(2);

        // The first send of "a" reached the broker but its completion was refused: that is a store failure, not a dispatch. The dispatch (and
        // the "sent" count that goes with it, on the next line of the dispatcher) is reported once, for the send whose completion was confirmed.
        var events = host.Logs.Entries.Where(entry => entry.EventId is 217 or 225).ToList();
        await Assert.That(events.Select(entry => entry.EventId).SequenceEqual([225, 217])).IsTrue();
        await Assert.That(events[0].Message).Contains("complete");
        await Assert.That(events[1].Message).Contains("Dispatched");
    }

    [Test]
    public async Task Refuse_to_stage_a_message_with_a_delivery_delay()
    {
        await using var host = await MessagingTestHost.StartAsync(builder => builder.UseInMemoryOutbox().MapPublisher<OrderPlaced>("orders"));

        var staged = host.Services.GetRequiredService<IOutbox>().Stage(new OrderPlaced("a"), new PublishOptions { DeliverAfter = TimeSpan.FromMinutes(1) });

        var error = ((Failure<OutboxEntry, Error>)staged).Error;
        await Assert.That(error).IsTypeOf<PublishError>();
        await Assert.That(error.Code).IsEqualTo(PublishError.DeliverAfterUnsupportedCode);
    }

    [Test]
    public async Task Stage_a_message_with_its_route_wire_name_and_a_stable_id()
    {
        await using var host = await MessagingTestHost.StartAsync(builder => builder.UseInMemoryOutbox().MapPublisher<OrderShipped>("shipping"));

        var entry = host.Services.GetRequiredService<IOutbox>()
            .Stage(new OrderShipped("s1"), new PublishOptions { MessageId = "fixed-id", OrderingKey = "o-1" })
            .GetValueOrThrow();

        await Assert.That(entry.Id).IsEqualTo("fixed-id");
        await Assert.That(entry.Destination).IsEqualTo("shipping");
        await Assert.That(entry.Type).IsEqualTo("order.shipped");
        await Assert.That(entry.OrderingKey).IsEqualTo("o-1");
        await Assert.That(entry.ContentType).IsEqualTo("application/json");
    }

    [Test]
    public async Task Fail_to_stage_a_message_without_a_route()
    {
        await using var host = await MessagingTestHost.StartAsync(builder => builder.UseInMemoryOutbox());

        var staged = host.Services.GetRequiredService<IOutbox>().Stage(new OrderPlaced("a"));

        await Assert.That(((Failure<OutboxEntry, Error>)staged).Error.Code).IsEqualTo("NO_ROUTE");
    }
}
