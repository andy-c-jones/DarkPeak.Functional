using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

public sealed class S3WriteShould
{
    private static string Steps(S3Harness harness) => string.Join(",", harness.Fake.Operations);

    // ----- Single PutObject

    [Test]
    public async Task Send_one_PutObject_for_a_known_length_and_make_create_only_conditional()
    {
        using var h = new S3Harness();
        var data = ContractStreams.Bytes(3_000);

        await h.Store.PutAsync(S3Harness.Key("docs/report.bin"), ResultAssert.Source(data), WriteMode.CreateOnly, data.Length).Ok();

        var request = h.Fake.Of(FakeOperation.PutObject).Single();
        await Assert.That(Steps(h)).IsEqualTo("PutObject");
        await Assert.That(request.Key).IsEqualTo("docs/report.bin");
        await Assert.That(request.Header("If-None-Match")).IsEqualTo("*");
        await Assert.That(request.Header("Content-Type")).IsEqualTo("application/octet-stream");
        await Assert.That(request.BodyLength).IsEqualTo(3_000L);
        await Assert.That(h.Fake.Bytes("docs/report.bin")).IsEquivalentTo(data);
    }

    [Test]
    public async Task Send_no_condition_when_replacing()
    {
        using var h = new S3Harness();
        var data = ContractStreams.Bytes(100);

        await h.Store.PutAsync(S3Harness.Key("k"), ResultAssert.Source(data), WriteMode.Replace, data.Length).Ok();
        await h.Store.PutAsync(S3Harness.Key("k"), ResultAssert.Source(data), WriteMode.Replace).Ok();

        await Assert.That(h.Fake.Of(FakeOperation.PutObject).All(r => r.Header("If-None-Match") is null)).IsTrue();
    }

    [Test]
    public async Task Send_one_PutObject_for_input_of_unknown_length_that_fits_in_a_part()
    {
        using var h = new S3Harness();
        var data = ContractStreams.Bytes(200_000);

        await h.Store.PutAsync(S3Harness.Key("small"), ResultAssert.Source(data), WriteMode.CreateOnly).Ok();

        await Assert.That(Steps(h)).IsEqualTo("PutObject");
        await Assert.That(h.Fake.Bytes("small")).IsEquivalentTo(data);
    }

    [Test]
    [Arguments(null)]
    [Arguments(0L)]
    public async Task Store_an_empty_object_with_one_PutObject(long? declared)
    {
        using var h = new S3Harness();

        await h.Store.PutAsync(S3Harness.Key("empty"), ResultAssert.Source([]), WriteMode.CreateOnly, declared).Ok();

        await Assert.That(Steps(h)).IsEqualTo("PutObject");
        await Assert.That(h.Fake.LengthOf("empty")).IsEqualTo(0L);
    }

    [Test]
    public async Task Send_one_PutObject_when_the_input_is_exactly_one_part()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);

        await h.Store.PutAsync(S3Harness.Key("one-part"), ResultAssert.Source(ContractStreams.Bytes(1024)), WriteMode.CreateOnly).Ok();

        await Assert.That(Steps(h)).IsEqualTo("PutObject");
    }

    // ----- Multipart

    [Test]
    public async Task Upload_a_known_length_above_the_single_put_limit_as_parts_and_put_the_condition_on_completion()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        var data = ContractStreams.Bytes(5_000);

        await h.Store.PutAsync(S3Harness.Key("big"), ResultAssert.Source(data), WriteMode.CreateOnly, data.Length).Ok();

        await Assert.That(Steps(h)).IsEqualTo(
            "InitiateMultipart,UploadPart,UploadPart,UploadPart,UploadPart,UploadPart,CompleteMultipart");
        await Assert.That(h.Fake.Of(FakeOperation.UploadPart).Select(r => r.BodyLength).ToArray())
            .IsEquivalentTo(new long[] { 1024, 1024, 1024, 1024, 904 });
        await Assert.That(h.Fake.Of(FakeOperation.InitiateMultipart).Single().Header("If-None-Match")).IsNull();
        await Assert.That(h.Fake.Of(FakeOperation.UploadPart).All(r => r.Header("If-None-Match") is null)).IsTrue();
        await Assert.That(h.Fake.Of(FakeOperation.CompleteMultipart).Single().Header("If-None-Match")).IsEqualTo("*");
        await Assert.That(h.Fake.Bytes("big")).IsEquivalentTo(data);
        await Assert.That(h.Fake.OpenUploads).IsEmpty();
    }

    [Test]
    public async Task Upload_unknown_length_input_in_parts_of_exactly_the_part_size_without_an_empty_last_part()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        var data = ContractStreams.Bytes(3 * 1024);

        await h.Store.PutAsync(S3Harness.Key("exact"), ResultAssert.Source(data), WriteMode.CreateOnly).Ok();

        await Assert.That(h.Fake.Of(FakeOperation.UploadPart).Select(r => r.BodyLength).ToArray())
            .IsEquivalentTo(new long[] { 1024, 1024, 1024 });
        await Assert.That(h.Fake.Bytes("exact")).IsEquivalentTo(data);
    }

    [Test]
    public async Task Carry_the_byte_that_proved_there_was_more_into_the_next_part()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        var data = ContractStreams.Bytes(1024 + 1);

        await h.Store.PutAsync(S3Harness.Key("plus-one"), ResultAssert.Source(data), WriteMode.CreateOnly).Ok();

        await Assert.That(h.Fake.Of(FakeOperation.UploadPart).Select(r => r.BodyLength).ToArray())
            .IsEquivalentTo(new long[] { 1024, 1 });
        await Assert.That(h.Fake.Bytes("plus-one")).IsEquivalentTo(data);
    }

    [Test]
    public async Task Make_parts_bigger_when_a_known_length_would_otherwise_need_too_many()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1);
        var data = ContractStreams.Bytes(30_000);

        await h.Store.PutAsync(S3Harness.Key("many"), ResultAssert.Source(data), WriteMode.CreateOnly, data.Length).Ok();

        // 30,000 bytes in at most 10,000 parts: three bytes each.
        await Assert.That(h.Fake.Of(FakeOperation.UploadPart).Count).IsEqualTo(10_000);
        await Assert.That(h.Fake.Bytes("many")).IsEquivalentTo(data);
    }

    [Test]
    public async Task Send_no_condition_on_a_multipart_replace()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        h.Fake.Seed("rep", [1, 2, 3]);
        var data = ContractStreams.Bytes(4_000);

        await h.Store.PutAsync(S3Harness.Key("rep"), ResultAssert.Source(data), WriteMode.Replace, data.Length).Ok();

        await Assert.That(h.Fake.Of(FakeOperation.CompleteMultipart).Single().Header("If-None-Match")).IsNull();
        await Assert.That(h.Fake.Bytes("rep")).IsEquivalentTo(data);
    }

    [Test]
    public async Task Start_the_upload_with_one_checksum_and_send_it_with_every_part_and_the_completion()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        var data = ContractStreams.Bytes(3_000);

        // The fake enforces S3's rule that a CRC32 upload's completion names the CRC32 of every part.
        await h.Store.PutAsync(S3Harness.Key("crc"), ResultAssert.Source(data), WriteMode.CreateOnly, data.Length).Ok();

        await Assert.That(h.Fake.Of(FakeOperation.InitiateMultipart).Single().Header("x-amz-checksum-algorithm")).IsEqualTo("CRC32");
        await Assert.That(h.Fake.Bytes("crc")).IsEquivalentTo(data);
    }

    [Test]
    public async Task Abort_the_upload_and_report_a_conflict_when_the_key_was_taken_meanwhile()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        var original = new byte[] { 9, 9, 9 };
        h.Fake.Intercept = (request, _) =>
        {
            if (request.Operation == FakeOperation.CompleteMultipart)
            {
                h.Fake.Seed(request.Key, original);
            }

            return Task.FromResult<HttpResponseMessage?>(null);
        };

        var error = await h.Store.PutAsync(
            S3Harness.Key("race"), ResultAssert.Source(ContractStreams.Bytes(4_000)), WriteMode.CreateOnly, 4_000).Fails<Unit, ConflictError>();

        await Assert.That(error.ConflictingResource).IsEqualTo("race");
        await Assert.That(error.Code).IsEqualTo("PreconditionFailed");
        await Assert.That(h.Fake.Operations[^1]).IsEqualTo("AbortMultipart");
        await Assert.That(h.Fake.OpenUploads).IsEmpty();
        await Assert.That(h.Fake.Bytes("race")).IsEquivalentTo(original);
    }

    [Test]
    public async Task Abort_the_upload_when_completion_fails_inside_a_200_response()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        h.Fake.Intercept = (request, _) => Task.FromResult<HttpResponseMessage?>(
            request.Operation == FakeOperation.CompleteMultipart
                ? FakeS3.ErrorResponse(System.Net.HttpStatusCode.OK, "InternalError", "We encountered an internal error. Please try again.")
                : null);

        var error = await h.Store.PutAsync(
            S3Harness.Key("late"), ResultAssert.Source(ContractStreams.Bytes(4_000)), WriteMode.CreateOnly, 4_000).Fails<Unit, StorageError>();

        await Assert.That(error.IsTransient).IsTrue();
        await Assert.That(error.Code).IsEqualTo("InternalError");
        await Assert.That(h.Fake.Operations[^1]).IsEqualTo("AbortMultipart");
        await Assert.That(h.Fake.Has("late")).IsFalse();
    }

    [Test]
    public async Task Abort_the_upload_and_rethrow_the_sources_own_exception_when_the_source_fails_between_parts()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        var failure = new InvalidOperationException("the source broke");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await h.Store.PutAsync(S3Harness.Key("broken"), new FailingStream(5_000, failure), WriteMode.CreateOnly));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(h.Fake.Operations).DoesNotContain("CompleteMultipart");
        await Assert.That(h.Fake.Operations[^1]).IsEqualTo("AbortMultipart");
        await Assert.That(h.Fake.OpenUploads).IsEmpty();
        await Assert.That(h.Fake.Has("broken")).IsFalse();
    }

    [Test]
    public async Task Send_nothing_when_the_source_fails_before_the_first_part_is_full()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        var failure = new InvalidOperationException("the source broke");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await h.Store.PutAsync(S3Harness.Key("early"), new FailingStream(300, failure), WriteMode.CreateOnly));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(h.Fake.Requests).IsEmpty();
    }

    [Test]
    public async Task Abort_the_upload_even_though_the_caller_cancelled()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        using var cts = new CancellationTokenSource();
        var partSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        h.Fake.Intercept = (request, _) =>
        {
            if (request.Operation == FakeOperation.UploadPart)
            {
                partSeen.TrySetResult();
            }

            return Task.FromResult<HttpResponseMessage?>(null);
        };

        var put = h.Store.PutAsync(
            S3Harness.Key("cancelled"), new EndlessStream(signalAfterBytes: 1), WriteMode.CreateOnly, cancellationToken: cts.Token);
        await partSeen.Task;
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await put);
        await Assert.That(h.Fake.Operations[^1]).IsEqualTo("AbortMultipart");
        await Assert.That(h.Fake.OpenUploads).IsEmpty();
        await Assert.That(h.Fake.Has("cancelled")).IsFalse();
    }

    [Test]
    public async Task Fail_with_a_validation_error_after_aborting_when_the_input_needs_more_than_ten_thousand_parts()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1);

        var error = await h.Store.PutAsync(
            S3Harness.Key("huge"), ResultAssert.Source(ContractStreams.Bytes(10_001)), WriteMode.CreateOnly).Fails<Unit, ValidationError>();

        await Assert.That(error.Code).IsEqualTo(S3ObjectStore.ContentTooLargeCode);
        await Assert.That(error.Message).Contains("raise PartSize");
        await Assert.That(h.Fake.Of(FakeOperation.UploadPart).Count).IsEqualTo(10_000);
        await Assert.That(h.Fake.Operations).DoesNotContain("CompleteMultipart");
        await Assert.That(h.Fake.Operations[^1]).IsEqualTo("AbortMultipart");
        await Assert.That(h.Fake.OpenUploads).IsEmpty();
    }

    [Test]
    public async Task Refuse_a_known_length_beyond_what_the_store_can_write_before_sending_anything()
    {
        using var h = new S3Harness();

        var error = await h.Store.PutAsync(
            S3Harness.Key("too-big"), ResultAssert.Source([]), WriteMode.CreateOnly, S3ObjectStoreOptions.MaximumObjectSizeBytes + 1)
            .Fails<Unit, ValidationError>();

        await Assert.That(error.Code).IsEqualTo(S3ObjectStore.ContentTooLargeCode);
        await Assert.That(error.Message).Contains(S3ObjectStoreOptions.MaximumObjectSizeBytes.ToString());
        await Assert.That(h.Fake.Requests).IsEmpty();
    }

    [Test]
    [Arguments(8L * 1024 * 1024, 30_000L)]
    [Arguments(8L * 1024 * 1024, 5_000_000_001L)]
    [Arguments(8L * 1024 * 1024, 1024L * 1024 * 1024 * 1024)]
    [Arguments(8L * 1024 * 1024, 6L * 1024 * 1024 * 1024 * 1024)]
    [Arguments(8L * 1024 * 1024, S3ObjectStoreOptions.MaximumObjectSizeBytes)]
    [Arguments(S3ObjectStoreOptions.MaximumPartSizeBytes, S3ObjectStoreOptions.MaximumObjectSizeBytes)]
    public async Task Size_the_parts_of_a_known_length_to_fit_ten_thousand_parts_of_at_most_one_gibibyte(long configured, long length)
    {
        var part = S3ObjectStore.PartSizeFor(configured, length);

        await Assert.That(part).IsGreaterThanOrEqualTo(configured);
        await Assert.That(part).IsLessThanOrEqualTo(S3ObjectStoreOptions.MaximumPartSizeBytes);
        await Assert.That((length + part - 1) / part).IsLessThanOrEqualTo(S3ObjectStoreOptions.MaximumPartCount);
    }

    [Test]
    public async Task Never_size_a_part_beyond_one_gibibyte_whatever_the_length()
    {
        var part = S3ObjectStore.PartSizeFor(8L * 1024 * 1024, long.MaxValue / 2);

        await Assert.That(part).IsEqualTo(S3ObjectStoreOptions.MaximumPartSizeBytes);
    }

    [Test]
    public async Task Suggest_a_bigger_part_size_only_when_one_would_help()
    {
        var raisable = S3ObjectStore.TooManyParts(8L * 1024 * 1024);
        var capped = S3ObjectStore.TooManyParts(S3ObjectStoreOptions.MaximumPartSizeBytes);

        await Assert.That(raisable.Message).Contains("raise PartSize");
        await Assert.That(capped.Message).DoesNotContain("raise PartSize");
        await Assert.That(capped.Message).Contains(S3ObjectStoreOptions.MaximumObjectSizeBytes.ToString());
        await Assert.That(capped.Code).IsEqualTo(S3ObjectStore.ContentTooLargeCode);
    }

    // ----- A wrong declared length commits nothing

    [Test]
    [Arguments(5_000, 1_000)]
    [Arguments(1_000, 5_000)]
    public async Task Commit_nothing_when_a_streamed_source_differs_from_the_declared_length(int declared, int actual)
    {
        using var h = new S3Harness();
        h.Fake.Seed("kept", [7]);

        var error = await h.Store.PutAsync(
            S3Harness.Key("kept"), ResultAssert.Source(ContractStreams.Bytes(actual)), WriteMode.Replace, declared).Fails<Unit, ValidationError>();

        await Assert.That(error.Code).IsEqualTo(StorageErrors.ContentLengthMismatchCode);
        await Assert.That(h.Fake.Bytes("kept")).IsEquivalentTo(new byte[] { 7 });
    }

    [Test]
    public async Task Send_nothing_when_zero_bytes_were_declared_and_the_source_has_some()
    {
        using var h = new S3Harness();

        var error = await h.Store.PutAsync(
            S3Harness.Key("zero"), ResultAssert.Source(ContractStreams.Bytes(10)), WriteMode.CreateOnly, 0).Fails<Unit, ValidationError>();

        await Assert.That(error.Code).IsEqualTo(StorageErrors.ContentLengthMismatchCode);
        await Assert.That(h.Fake.Requests).IsEmpty();
    }

    [Test]
    [Arguments(5_000, 3_000)]
    [Arguments(3_000, 5_000)]
    [Arguments(3_000, 0)]
    public async Task Abort_the_upload_when_a_multipart_source_differs_from_the_declared_length(int declared, int actual)
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);

        var error = await h.Store.PutAsync(
            S3Harness.Key("mismatch"), ResultAssert.Source(ContractStreams.Bytes(actual)), WriteMode.CreateOnly, declared).Fails<Unit, ValidationError>();

        await Assert.That(error.Code).IsEqualTo(StorageErrors.ContentLengthMismatchCode);
        await Assert.That(h.Fake.Operations).DoesNotContain("CompleteMultipart");
        await Assert.That(h.Fake.OpenUploads).IsEmpty();
        await Assert.That(h.Fake.Has("mismatch")).IsFalse();
    }

    // ----- Names

    [Test]
    public async Task Apply_the_base_prefix_to_the_object_name()
    {
        using var h = new S3Harness(o => o.BasePrefix = S3Harness.Prefix("tenant-1/v1/"));

        await h.Store.PutAsync(S3Harness.Key("a/b"), ResultAssert.Source([1]), WriteMode.CreateOnly).Ok();

        await Assert.That(h.Fake.Names.ToArray()).IsEquivalentTo(new[] { "tenant-1/v1/a/b" });
    }

    [Test]
    public async Task Refuse_a_key_that_is_too_long_with_the_base_prefix_before_sending_anything()
    {
        var basePrefix = string.Concat(Enumerable.Repeat("aaaaaaaaa/", 102));
        using var h = new S3Harness(o => o.BasePrefix = S3Harness.Prefix(basePrefix));

        var error = await h.Store.PutAsync(S3Harness.Key("abcde"), ResultAssert.Source([1]), WriteMode.CreateOnly).Fails<Unit, ValidationError>();

        await Assert.That(error.Code).IsEqualTo(StorageErrors.KeyBudgetExceededCode);
        await Assert.That(h.Fake.Requests).IsEmpty();
    }

    [Test]
    public async Task Send_the_expected_bucket_owner_with_every_request_when_one_is_configured()
    {
        using var h = new S3Harness(o => o.ExpectedBucketOwner = "123456789012");
        var key = S3Harness.Key("owned");

        await h.Store.PutAsync(key, ResultAssert.Source([1]), WriteMode.CreateOnly).Ok();
        await h.Store.FindAsync(key).Ok();
        await h.Store.ReadAsync(key, c => Task.FromResult(Result.Success<int, Error>(1))).Ok();
        await h.Store.DeleteAsync(key).Ok();
        await h.Store.ListAsync(StoragePrefix.Root).ToResultsAsync();

        await Assert.That(h.Fake.Requests.All(r => r.Header("x-amz-expected-bucket-owner") == "123456789012")).IsTrue();
    }

    // ----- Through WriteAsync

    [Test]
    public async Task Publish_nothing_and_send_no_request_when_a_write_callback_fails_before_producing_a_part()
    {
        using var h = new S3Harness();
        var failure = new InvalidOperationException("nothing to write");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await h.Store.WriteAsync(S3Harness.Key("cb"), WriteMode.CreateOnly, _ => throw failure));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(h.Fake.Requests).IsEmpty();
    }

    [Test]
    public async Task Abort_the_upload_when_a_write_callback_fails_after_producing_several_parts()
    {
        using var h = S3Harness.WithTinyParts(partSize: 1024);
        var failure = new InvalidOperationException("broke halfway");

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await h.Store.WriteAsync(S3Harness.Key("cb-late"), WriteMode.CreateOnly, async stream =>
            {
                await stream.WriteAsync(ContractStreams.Bytes(10_000));
                throw failure;
            }));

        await Assert.That(thrown).IsSameReferenceAs(failure);
        await Assert.That(h.Fake.Operations).DoesNotContain("CompleteMultipart");
        await Assert.That(h.Fake.OpenUploads).IsEmpty();
        await Assert.That(h.Fake.Has("cb-late")).IsFalse();
    }
}
