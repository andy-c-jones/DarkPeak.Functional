using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

/// <summary>Writes must never hold more of the input than one part, however much goes through.</summary>
public sealed class S3StreamingShould
{
    private const int Mebibyte = 1024 * 1024;

    [Test]
    public async Task Stream_a_large_known_length_upload_with_a_bounded_lead_over_what_the_service_has_consumed()
    {
        const long size = 64L * Mebibyte;
        using var h = new S3Harness(configureFake: fake => fake.RetainBodies = false);
        var source = new CountingStream(new PatternStream(size));
        var maxLead = 0L;
        h.Fake.OnBodyBytes = consumed => InterlockedMax(ref maxLead, source.BytesRead - consumed);

        await h.Store.PutAsync(S3Harness.Key("large"), source, WriteMode.CreateOnly, size).Ok();

        await Assert.That(h.Fake.LengthOf("large")).IsEqualTo(size);
        await Assert.That(source.BytesRead).IsEqualTo(size);
        await Assert.That(maxLead).IsLessThan(8L * Mebibyte);
        await Assert.That(h.Fake.Operations.ToArray()).IsEquivalentTo(new[] { "PutObject" });
    }

    [Test]
    public async Task Hold_at_most_one_part_when_the_length_is_unknown()
    {
        const long size = 40L * Mebibyte;
        const int partSize = 5 * Mebibyte;
        using var h = new S3Harness(
            o => o.PartSize = partSize,
            fake => fake.RetainBodies = false);
        var source = new CountingStream(new PatternStream(size));
        var maxLead = 0L;
        h.Fake.OnBodyBytes = consumed => InterlockedMax(ref maxLead, source.BytesRead - consumed);

        await h.Store.PutAsync(S3Harness.Key("unknown"), source, WriteMode.CreateOnly).Ok();

        await Assert.That(h.Fake.LengthOf("unknown")).IsEqualTo(size);
        await Assert.That(h.Fake.Of(FakeOperation.UploadPart).Count).IsEqualTo(8);
        await Assert.That(maxLead).IsLessThanOrEqualTo(partSize + 1);
    }

    [Test]
    public async Task Stream_a_write_callback_without_holding_more_than_one_part()
    {
        const long size = 24L * Mebibyte;
        const int partSize = 5 * Mebibyte;
        using var h = new S3Harness(o => o.PartSize = partSize, fake => fake.RetainBodies = false);
        var written = 0L;
        var maxLead = 0L;
        h.Fake.OnBodyBytes = consumed => InterlockedMax(ref maxLead, Interlocked.Read(ref written) - consumed);

        await h.Store.WriteAsync(S3Harness.Key("callback"), WriteMode.CreateOnly, async stream =>
        {
            var chunk = ContractStreams.Bytes(64 * 1024);
            for (long sent = 0; sent < size; sent += chunk.Length)
            {
                Interlocked.Add(ref written, chunk.Length);
                await stream.WriteAsync(chunk);
            }
        }).Ok();

        await Assert.That(h.Fake.LengthOf("callback")).IsEqualTo(size);
        // The part being filled, plus the small bounded pipe between the callback and the store.
        await Assert.That(maxLead).IsLessThanOrEqualTo(partSize + 1 + 512 * 1024);
    }

    [Test]
    public async Task Round_trip_content_through_a_multipart_upload_unchanged()
    {
        using var h = S3Harness.WithTinyParts(partSize: 4096);
        var data = ContractStreams.Bytes(100_000);

        await h.Store.PutAsync(S3Harness.Key("round"), ResultAssert.Source(data), WriteMode.CreateOnly).Ok();
        await using var content = await h.Store.OpenReadAsync(S3Harness.Key("round")).Ok();

        await Assert.That(await ContractStreams.ReadAllAsync(content.Stream)).IsEquivalentTo(data);
    }

    private static void InterlockedMax(ref long target, long value)
    {
        long current;
        while (value > (current = Interlocked.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current)
            {
                return;
            }
        }
    }
}
