namespace DarkPeak.Functional.Messaging.InMemory;

/// <summary>A delivery and its place in the queue: the order in which it was published, which it keeps when it is handed back.</summary>
internal readonly record struct Envelope(long Sequence, Delivery Delivery);

/// <summary>
/// The messages of one in-memory queue, in publish order. A consumer takes a message from it and either settles it or returns it to its place, so
/// a message that is handed back (a consumer that stops, a restart) is delivered again before anything that was published after it.
/// </summary>
internal sealed class DeliveryQueue
{
    private readonly Lock _lock = new();
    private readonly List<Envelope> _items = [];
    private readonly Dictionary<string, int> _inFlight = [];
    private long _sequence;
    private TaskCompletionSource _changed = Fresh();

    /// <summary>Gets the number of messages waiting.</summary>
    internal int Count
    {
        get
        {
            lock (_lock)
                return _items.Count;
        }
    }

    /// <summary>
    /// Gets a task that completes the next time the queue changes (a message arrives, one is returned, or <see cref="Pulse"/> is called). Take it
    /// before looking at the queue, then wait on it when there was nothing to take: a change in between is not missed.
    /// </summary>
    internal Task Changed
    {
        get
        {
            lock (_lock)
                return _changed.Task;
        }
    }

    internal void Enqueue(Delivery delivery)
    {
        lock (_lock)
        {
            _items.Add(new Envelope(++_sequence, delivery));
            Pulse();
        }
    }

    /// <summary>Puts a message back where it was published, ahead of everything published after it.</summary>
    internal void Return(Envelope envelope)
    {
        lock (_lock)
        {
            var index = _items.FindIndex(item => item.Sequence > envelope.Sequence);
            _items.Insert(index < 0 ? _items.Count : index, envelope);
            Pulse();
        }
    }

    /// <summary>Takes the first message that <paramref name="accept"/> agrees to, in publish order.</summary>
    internal bool TryTake(Func<Delivery, bool> accept, out Envelope envelope)
    {
        lock (_lock)
        {
            var index = _items.FindIndex(item => accept(item.Delivery));
            if (index < 0)
            {
                envelope = default;
                return false;
            }

            envelope = _items[index];
            _items.RemoveAt(index);
            return true;
        }
    }

    /// <summary>
    /// Takes, in publish order, the first message whose ordering key has fewer than <paramref name="window"/> deliveries in flight on this queue,
    /// and counts it in flight in the same step. The count belongs to the queue, not to a consumer, so a second consumer on the same queue cannot
    /// take the next message of a key while the first still holds an earlier one. Call <see cref="EndKey"/> when the delivery has left the consumer.
    /// </summary>
    internal bool TryTakeKeyed(int window, out Envelope envelope)
    {
        lock (_lock)
        {
            var index = _items.FindIndex(item => _inFlight.GetValueOrDefault(item.Delivery.OrderingKey ?? "") < window);
            if (index < 0)
            {
                envelope = default;
                return false;
            }

            envelope = _items[index];
            _items.RemoveAt(index);
            var key = envelope.Delivery.OrderingKey ?? "";
            _inFlight[key] = _inFlight.GetValueOrDefault(key) + 1;
            return true;
        }
    }

    /// <summary>Ends a delivery counted by <see cref="TryTakeKeyed"/>: the key's state is dropped when nothing of it is left in flight.</summary>
    internal void EndKey(string key)
    {
        lock (_lock)
        {
            var count = _inFlight.GetValueOrDefault(key) - 1;
            if (count > 0)
                _inFlight[key] = count;
            else
                _inFlight.Remove(key);

            Pulse();
        }
    }

    /// <summary>Gets the number of ordering keys that have a delivery in flight.</summary>
    internal int KeysInFlight
    {
        get
        {
            lock (_lock)
                return _inFlight.Count;
        }
    }

    internal void Pulse()
    {
        lock (_lock)
        {
            _changed.TrySetResult();
            _changed = Fresh();
        }
    }

    private static TaskCompletionSource Fresh() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
