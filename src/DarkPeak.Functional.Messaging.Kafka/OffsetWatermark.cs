namespace DarkPeak.Functional.Messaging.Kafka;

// A partition's prefix is contiguous in *poll order*. Compaction and transaction markers can leave numeric gaps.
// Only the poll loop mutates this object, and each new assignment gets a fresh one.
internal sealed class OffsetWatermark
{
    private readonly Queue<long> _polled = [];
    private readonly HashSet<long> _pending = [];

    internal int Count => _polled.Count;
    internal long Highest { get; private set; } = -1;
    internal long? Next { get; private set; }
    internal long? FirstPending => _polled.TryPeek(out var first) ? first : null;

    internal bool Track(long offset)
    {
        // A seek back for an ordered handback can cross already settled messages of another key.
        if (offset <= Highest)
            return _pending.Contains(offset);

        Highest = offset;
        _polled.Enqueue(offset);
        _pending.Add(offset);
        return true;
    }

    internal void Settle(long offset)
    {
        if (!_pending.Remove(offset))
            return;

        while (_polled.TryPeek(out var first) && !_pending.Contains(first))
            Next = _polled.Dequeue() + 1;
    }
}
