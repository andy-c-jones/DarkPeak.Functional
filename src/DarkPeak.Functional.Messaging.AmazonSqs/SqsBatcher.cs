using System.Threading.Channels;

namespace DarkPeak.Functional.Messaging.AmazonSqs;

// Group commit for settlement. An operation is flushed as soon as it arrives, by a batch call of up to ten operations; while a call is in
// flight the operations that arrive wait and go together in the next one. Nothing waits on a timer, so a lone acknowledgement costs the
// same as a single call, and a busy consumer pays one request per ten messages.
internal sealed class SqsBatcher<TOperation> where TOperation : notnull
{
    private readonly Channel<(TOperation Operation, TaskCompletionSource<SettleOutcome> Done)> _channel =
        Channel.CreateUnbounded<(TOperation, TaskCompletionSource<SettleOutcome>)>(new UnboundedChannelOptions { SingleReader = true });

    private readonly Func<IReadOnlyList<TOperation>, Task<SettleOutcome[]>> _flush;
    private readonly int _maxBatch;
    private readonly Task _pump;

    public SqsBatcher(Func<IReadOnlyList<TOperation>, Task<SettleOutcome[]>> flush, int maxBatch = 10)
    {
        _flush = flush;
        _maxBatch = maxBatch;
        _pump = Task.Run(PumpAsync);
    }

    public Task<SettleOutcome> SubmitAsync(TOperation operation)
    {
        var done = new TaskCompletionSource<SettleOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_channel.Writer.TryWrite((operation, done)))
            done.SetResult(SettleOutcome.Retry);

        return done.Task;
    }

    public Task CompleteAsync()
    {
        _channel.Writer.TryComplete();
        return _pump;
    }

    private async Task PumpAsync()
    {
        var reader = _channel.Reader;
        var batch = new List<(TOperation Operation, TaskCompletionSource<SettleOutcome> Done)>(_maxBatch);
        while (await reader.WaitToReadAsync())
        {
            batch.Clear();
            while (batch.Count < _maxBatch && reader.TryRead(out var item))
                batch.Add(item);

            if (batch.Count == 0)
                continue;

            SettleOutcome[] outcomes;
            try
            {
                outcomes = await _flush([.. batch.Select(static item => item.Operation)]);
            }
            catch (Exception)
            {
                outcomes = [];
            }

            for (var i = 0; i < batch.Count; i++)
                batch[i].Done.TrySetResult(i < outcomes.Length ? outcomes[i] : SettleOutcome.Retry);
        }
    }
}
