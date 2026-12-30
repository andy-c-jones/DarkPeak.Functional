namespace DarkPeak.Functional.Messaging.Kafka.Tests;

public sealed class OffsetWatermarkShould
{
    [Test]
    public async Task Never_pass_an_unsettled_offset_even_with_gaps_duplicates_and_out_of_order_completions()
    {
        var random = new Random(25);
        for (var iteration = 0; iteration < 3000; iteration++)
        {
            var watermark = new OffsetWatermark();
            var offsets = new List<long>();
            long next = random.Next(1, 1000);
            var count = random.Next(2, 40);
            for (var index = 0; index < count; index++)
            {
                next += random.Next(1, 20);
                offsets.Add(next);
                watermark.Track(next);
            }

            var complete = new HashSet<long>();
            foreach (var offset in offsets.OrderBy(_ => random.Next()).Take(random.Next(1, count + 1)))
            {
                complete.Add(offset);
                watermark.Settle(offset);
                watermark.Settle(offset);
                watermark.Settle(-1);
                var prefix = offsets.TakeWhile(complete.Contains).ToList();
                long? expected = prefix.Count == 0 ? null : prefix[^1] + 1;
                if (watermark.Next != expected || watermark.Count != count - prefix.Count)
                    throw new InvalidOperationException($"Incorrect prefix at iteration {iteration}, offset {offset}.");
            }
        }

        var replay = new OffsetWatermark();
        replay.Track(9);
        replay.Track(13);
        replay.Track(20);
        replay.Settle(13);
        await Assert.That(replay.Track(9)).IsTrue();
        await Assert.That(replay.Track(13)).IsFalse();
        replay.Settle(9);
        await Assert.That(replay.Next).IsEqualTo(14L);
        await Assert.That(replay.FirstPending).IsEqualTo(20L);
    }
}
