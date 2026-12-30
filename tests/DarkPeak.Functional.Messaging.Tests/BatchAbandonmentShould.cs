using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace DarkPeak.Functional.Messaging.Tests;

/// <summary>Lets a test decide, per call, what the batch handler does and wait for it, including while it is blocked.</summary>
public sealed class Gates
{
    public Func<IReadOnlyList<BatchItem<OrderPlaced>>, CancellationToken, Task<IReadOnlyList<Result<Unit, Error>>>> Handle { get; set; } =
        static (batch, _) => Task.FromResult<IReadOnlyList<Result<Unit, Error>>>([.. batch.Select(_ => Script<OrderPlaced>.Ok)]);
}

public sealed class GatedBatchHandler(Gates gates, Recorder recorder) : IBatchMessageHandler<OrderPlaced>
{
    public Task<IReadOnlyList<Result<Unit, Error>>> HandleAsync(IReadOnlyList<BatchItem<OrderPlaced>> batch, CancellationToken cancellationToken)
    {
        recorder.Add("[" + string.Join(",", batch.Select(item => $"{item.Message.Id}#{item.Context.DeliveryAttempt}")) + "]");
        return gates.Handle(batch, cancellationToken);
    }
}

/// <summary>A transport that only hands the test the delivery processor, so the test plays the broker and its per-delivery abandon token.</summary>
public sealed class ProcessorTransport : IMessageTransport
{
    private readonly TaskCompletionSource<DeliveryProcessor> _processor = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string System => "fake";

    public Task<Result<Unit, Error>> SendAsync(OutboundMessage message, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success<Unit, Error>(Unit.Value));

    public Task<Result<IConsumerHandle, Error>> StartConsumingAsync(
        ConsumeEndpoint endpoint, DeliveryProcessor process, CancellationToken cancellationToken)
    {
        _processor.TrySetResult(process);
        return Task.FromResult(Result.Success<IConsumerHandle, Error>(new Handle()));
    }

    /// <summary>Delivers a message the way a broker would and returns what the runtime answers.</summary>
    public async Task<Disposition> DeliverAsync(string id, CancellationToken abandon = default, string? orderingKey = null, int attempt = 1)
    {
        var process = await _processor.Task;
        return await process(
            new Delivery
            {
                MessageId = id,
                Source = "orders",
                ContentType = "application/json",
                Body = JsonSerializer.SerializeToUtf8Bytes(new OrderPlaced(id)),
                DeliveryAttempt = attempt,
                OrderingKey = orderingKey,
            },
            abandon);
    }

    private sealed class Handle : IConsumerHandle
    {
        public ConsumerHandleStatus Status { get; } = new(ConsumerState.Running, DateTimeOffset.UtcNow);

        public Task PauseAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ResumeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

// A transport can take one delivery away from the consumer (a Kafka partition is revoked, a Service Bus lock is lost) by cancelling the
// token it passed with it. The batch consumer must then stop that item wherever it is, without disturbing the others.
public sealed class BatchAbandonmentShould
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private static async Task<(MessagingTestHost Host, ProcessorTransport Transport)> StartAsync(
        Gates gates, Recorder recorder, bool ordered = false, int concurrency = 1, int batchSize = 2)
    {
        var transport = new ProcessorTransport();
        var host = await MessagingTestHost.StartAsync(
            builder => builder.AddBatchConsumer<OrderPlaced, GatedBatchHandler>(o => o with
            {
                Queue = "orders",
                Ordered = ordered,
                MaxBatchSize = batchSize,
                MaxBatchWait = TimeSpan.FromMilliseconds(100),
                MaxConcurrency = concurrency,
                RedeliveryBackoff = _ => TimeSpan.FromMilliseconds(5),
                ShutdownGracePeriod = TimeSpan.FromSeconds(1),
            }),
            services => services.AddSingleton(gates).AddSingleton(recorder).AddSingleton<IMessageTransport>(transport),
            useInMemory: false);
        return (host, transport);
    }

    [Test]
    public async Task Hand_back_an_item_that_waits_for_a_slot_without_running_it_and_leave_its_batch_mate_alone()
    {
        var recorder = new Recorder();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gates = new Gates();
        var calls = 0;
        gates.Handle = async (batch, _) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                await release.Task;

            return [.. batch.Select(_ => Script<OrderPlaced>.Ok)];
        };
        var (host, transport) = await StartAsync(gates, recorder);
        await using var running = host;

        // The first batch holds the only slot.
        var first = Task.WhenAll(transport.DeliverAsync("a"), transport.DeliverAsync("b"));
        await recorder.WaitForAsync(1);

        using var lost = new CancellationTokenSource();
        var x = transport.DeliverAsync("x", lost.Token);
        var y = transport.DeliverAsync("y");
        await Task.Delay(400);
        await lost.CancelAsync();

        // x is handed back at once, while the slot is still taken and its batch is waiting for it.
        var handedBack = await x.WaitAsync(Patience);
        release.SetResult();
        var firstBatch = await first.WaitAsync(Patience);
        var behind = await y.WaitAsync(Patience);
        var events = await recorder.WaitForAsync(2);

        await Assert.That(handedBack).IsTypeOf<Redeliver>();
        await Assert.That(firstBatch.All(d => d is Acknowledge)).IsTrue();
        await Assert.That(behind).IsTypeOf<Acknowledge>();
        await Assert.That(events).IsEquivalentTo(["[a#1,b#1]", "[y#1]"]);
    }

    [Test]
    public async Task Cancel_a_blocked_handler_when_every_item_of_its_batch_is_taken_away_and_free_the_slot()
    {
        var recorder = new Recorder();
        var cancelled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var gates = new Gates();
        var calls = 0;
        gates.Handle = async (batch, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                try
                {
                    await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, token);
                }
                catch (OperationCanceledException)
                {
                    cancelled.SetResult(true);
                    throw;
                }
            }

            return [.. batch.Select(_ => Script<OrderPlaced>.Ok)];
        };
        var (host, transport) = await StartAsync(gates, recorder);
        await using var running = host;

        using var lostA = new CancellationTokenSource();
        using var lostB = new CancellationTokenSource();
        var a = transport.DeliverAsync("a", lostA.Token);
        var b = transport.DeliverAsync("b", lostB.Token);
        await recorder.WaitForAsync(1);

        await lostA.CancelAsync();
        await Task.Delay(100);
        var stillRunning = cancelled.Task.IsCompleted;
        await lostB.CancelAsync();

        var handlerWasCancelled = await cancelled.Task.WaitAsync(Patience);
        var dispositions = await Task.WhenAll(a.WaitAsync(Patience), b.WaitAsync(Patience));

        // The slot is free again: the next batch is handled.
        var c = transport.DeliverAsync("c");
        var d = transport.DeliverAsync("d");
        await Task.WhenAll(c, d).WaitAsync(Patience);
        var events = await recorder.WaitForAsync(2);

        await Assert.That(stillRunning).IsFalse();
        await Assert.That(handlerWasCancelled).IsTrue();
        await Assert.That(dispositions.All(disposition => disposition is Redeliver)).IsTrue();
        await Assert.That(events).IsEquivalentTo(["[a#1,b#1]", "[c#1,d#1]"]);
    }

    [Test]
    public async Task Let_the_handler_finish_when_only_one_item_of_its_batch_is_taken_away_and_settle_the_other()
    {
        var recorder = new Recorder();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sawCancellation = false;
        var gates = new Gates
        {
            Handle = async (batch, token) =>
            {
                await release.Task;
                sawCancellation = token.IsCancellationRequested;
                return [.. batch.Select(_ => Script<OrderPlaced>.Ok)];
            },
        };
        var (host, transport) = await StartAsync(gates, recorder);
        await using var running = host;

        using var lost = new CancellationTokenSource();
        var a = transport.DeliverAsync("a", lost.Token);
        var b = transport.DeliverAsync("b");
        await recorder.WaitForAsync(1);

        await lost.CancelAsync();
        var handedBack = await a.WaitAsync(Patience);
        release.SetResult();
        var settled = await b.WaitAsync(Patience);

        await Assert.That(handedBack).IsTypeOf<Redeliver>();
        await Assert.That(settled).IsTypeOf<Acknowledge>();
        await Assert.That(sawCancellation).IsFalse();
    }

    [Test]
    public async Task Hand_back_the_items_behind_an_abandoned_one_in_an_ordered_batch()
    {
        var recorder = new Recorder();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gates = new Gates
        {
            Handle = async (batch, _) =>
            {
                await release.Task;
                return [.. batch.Select(_ => Script<OrderPlaced>.Ok)];
            },
        };
        var (host, transport) = await StartAsync(gates, recorder, ordered: true);
        await using var running = host;

        using var lost = new CancellationTokenSource();
        var first = transport.DeliverAsync("a1", lost.Token, "A");
        var second = transport.DeliverAsync("a2", default, "A");
        await recorder.WaitForAsync(1);

        await lost.CancelAsync();
        await first.WaitAsync(Patience);
        release.SetResult();
        var behind = await second.WaitAsync(Patience);

        // a2 must not be settled without a1: the broker redelivers it, in order.
        await Assert.That(behind).IsTypeOf<Redeliver>();
    }

    [Test]
    public async Task Hand_back_the_items_behind_an_abandoned_head_while_an_ordered_batch_is_still_forming()
    {
        var recorder = new Recorder();
        var (host, transport) = await StartAsync(new Gates(), recorder, ordered: true, batchSize: 3);
        await using var running = host;

        // Two of the three the batch waits for are in, and the head is taken away before the wait is over.
        using var lost = new CancellationTokenSource();
        var head = transport.DeliverAsync("a1", lost.Token, "A");
        var behind = transport.DeliverAsync("a2", default, "A");
        await lost.CancelAsync();
        var dispositions = await Task.WhenAll(head, behind).WaitAsync(Patience);
        var events = await recorder.SettleAsync(TimeSpan.FromMilliseconds(500));

        // a2 must not run without a1, however the batch wait ends: it goes back to the broker with it.
        await Assert.That(dispositions.All(disposition => disposition is Redeliver)).IsTrue();
        await Assert.That(events).IsEmpty();
    }

    [Test]
    public async Task Keep_an_unordered_batch_going_without_the_item_that_was_taken_away_while_it_was_forming()
    {
        var recorder = new Recorder();
        var (host, transport) = await StartAsync(new Gates(), recorder, batchSize: 3);
        await using var running = host;

        using var lost = new CancellationTokenSource();
        var head = transport.DeliverAsync("a1", lost.Token);
        var behind = transport.DeliverAsync("a2");
        await lost.CancelAsync();
        var dispositions = await Task.WhenAll(head, behind).WaitAsync(Patience);
        var events = await recorder.WaitForAsync(1);

        // Without an order to keep, the others are not held back by the one that is gone.
        await Assert.That(dispositions[0]).IsTypeOf<Redeliver>();
        await Assert.That(dispositions[1]).IsTypeOf<Acknowledge>();
        await Assert.That(events).IsEquivalentTo(["[a2#1]"]);
    }
}
