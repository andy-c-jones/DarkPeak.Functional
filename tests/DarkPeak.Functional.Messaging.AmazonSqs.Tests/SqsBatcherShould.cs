using System.Collections.Concurrent;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

public sealed class SqsBatcherShould
{
    private static readonly SettleOutcome[] None = [];

    private static async Task<SettleOutcome[]> AllDoneAsync(IReadOnlyList<int> batch) =>
        await Task.FromResult(batch.Select(static _ => SettleOutcome.Done).ToArray());

    [Test]
    public async Task Flush_a_lone_operation_at_once_without_waiting_for_company()
    {
        var batches = new ConcurrentQueue<int[]>();
        var batcher = new SqsBatcher<int>(batch =>
        {
            batches.Enqueue([.. batch]);
            return AllDoneAsync(batch);
        });

        var outcome = await batcher.SubmitAsync(1).WaitAsync(Poll.Patience);
        await batcher.CompleteAsync();

        await Assert.That(outcome).IsEqualTo(SettleOutcome.Done);
        await Assert.That(batches.Single().Single()).IsEqualTo(1);
    }

    [Test]
    public async Task Send_the_operations_that_arrive_during_a_call_together_in_batches_of_ten_in_order()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batches = new ConcurrentQueue<int[]>();
        var batcher = new SqsBatcher<int>(async batch =>
        {
            batches.Enqueue([.. batch]);
            first.TrySetResult();
            await release.Task;
            return await AllDoneAsync(batch);
        });

        var pending = new List<Task<SettleOutcome>> { batcher.SubmitAsync(0) };
        await first.Task.WaitAsync(Poll.Patience);
        for (var i = 1; i <= 25; i++)
            pending.Add(batcher.SubmitAsync(i));

        release.SetResult();
        var outcomes = await Task.WhenAll(pending).WaitAsync(Poll.Patience);
        await batcher.CompleteAsync();

        await Assert.That(outcomes.All(static outcome => outcome == SettleOutcome.Done)).IsTrue();
        await Assert.That(batches.Select(static batch => batch.Length).ToArray()).IsEquivalentTo([1, 10, 10, 5], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(batches.SelectMany(static batch => batch).ToArray()).IsEquivalentTo(Enumerable.Range(0, 26).ToArray(), TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Respect_a_smaller_batch_size()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sizes = new ConcurrentQueue<int>();
        var batcher = new SqsBatcher<int>(
            async batch =>
            {
                sizes.Enqueue(batch.Count);
                first.TrySetResult();
                await release.Task;
                return await AllDoneAsync(batch);
            },
            maxBatch: 3);

        var pending = new List<Task<SettleOutcome>> { batcher.SubmitAsync(0) };
        await first.Task.WaitAsync(Poll.Patience);
        for (var i = 1; i <= 7; i++)
            pending.Add(batcher.SubmitAsync(i));

        release.SetResult();
        await Task.WhenAll(pending).WaitAsync(Poll.Patience);
        await batcher.CompleteAsync();

        await Assert.That(sizes.ToArray()).IsEquivalentTo([1, 3, 3, 1], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Give_every_operation_the_outcome_that_is_at_its_position()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var batcher = new SqsBatcher<int>(async batch =>
        {
            first.TrySetResult();
            await release.Task;
            return [.. batch.Select(static value => value % 3 == 0 ? SettleOutcome.Done : value % 3 == 1 ? SettleOutcome.Gone : SettleOutcome.Retry)];
        });

        var pending = new List<Task<SettleOutcome>> { batcher.SubmitAsync(0) };
        await first.Task.WaitAsync(Poll.Patience);
        for (var i = 1; i < 6; i++)
            pending.Add(batcher.SubmitAsync(i));

        release.SetResult();
        var outcomes = await Task.WhenAll(pending).WaitAsync(Poll.Patience);
        await batcher.CompleteAsync();

        await Assert.That(outcomes).IsEquivalentTo(
            [SettleOutcome.Done, SettleOutcome.Gone, SettleOutcome.Retry, SettleOutcome.Done, SettleOutcome.Gone, SettleOutcome.Retry],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Answer_retry_for_a_batch_whose_flush_threw_and_go_on_with_the_next()
    {
        var calls = 0;
        var batcher = new SqsBatcher<int>(batch => Interlocked.Increment(ref calls) == 1
            ? throw new InvalidOperationException("the call failed")
            : AllDoneAsync(batch));

        var failed = await batcher.SubmitAsync(1).WaitAsync(Poll.Patience);
        var next = await batcher.SubmitAsync(2).WaitAsync(Poll.Patience);
        await batcher.CompleteAsync();

        await Assert.That(failed).IsEqualTo(SettleOutcome.Retry);
        await Assert.That(next).IsEqualTo(SettleOutcome.Done);
    }

    [Test]
    public async Task Answer_retry_for_an_operation_the_flush_gave_no_outcome_for()
    {
        var batcher = new SqsBatcher<int>(static _ => Task.FromResult(None));

        var outcome = await batcher.SubmitAsync(1).WaitAsync(Poll.Patience);
        await batcher.CompleteAsync();

        await Assert.That(outcome).IsEqualTo(SettleOutcome.Retry);
    }

    [Test]
    public async Task Flush_what_was_submitted_before_it_was_completed_and_answer_retry_for_what_comes_after()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var flushed = new ConcurrentQueue<int>();
        var batcher = new SqsBatcher<int>(async batch =>
        {
            foreach (var value in batch)
                flushed.Enqueue(value);

            first.TrySetResult();
            await release.Task;
            return await AllDoneAsync(batch);
        });

        var inFlight = batcher.SubmitAsync(1);
        await first.Task.WaitAsync(Poll.Patience);
        var queued = batcher.SubmitAsync(2);
        var closing = batcher.CompleteAsync();
        var late = await batcher.SubmitAsync(3).WaitAsync(Poll.Patience);

        release.SetResult();
        await closing.WaitAsync(Poll.Patience);

        await Assert.That(await inFlight).IsEqualTo(SettleOutcome.Done);
        await Assert.That(await queued).IsEqualTo(SettleOutcome.Done);
        await Assert.That(late).IsEqualTo(SettleOutcome.Retry);
        await Assert.That(flushed.ToArray()).IsEquivalentTo([1, 2], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }
}
