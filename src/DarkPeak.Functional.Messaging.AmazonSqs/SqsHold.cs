namespace DarkPeak.Functional.Messaging.AmazonSqs;

// How long a message is certain to stay hidden from everyone else. SQS answers a settling call that carries the receipt handle of an earlier
// receive with success and does nothing when the message has been received again since (a standard queue) or with an error (a FIFO queue), so
// the only way to know that a handle is still good is to keep the time. A hold counts from the moment its request was sent, because the broker
// takes the request some time after that and never before, and it ends a margin early, for the time a settling call needs to arrive and for
// clocks that differ a little.
internal static class SqsHold
{
    private static readonly TimeSpan MaxMargin = TimeSpan.FromSeconds(1);

    public static TimeSpan Margin(TimeSpan hold) => TimeSpan.FromTicks(Math.Min(MaxMargin.Ticks, hold.Ticks / 10));

    // The timestamp up to which a hold of the given length, asked for at the timestamp sent, is certain to last.
    public static long Until(TimeProvider time, long sent, TimeSpan hold) =>
        sent + (long)((hold - Margin(hold)).TotalSeconds * time.TimestampFrequency);
}
