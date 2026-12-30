using System.Net;
using Amazon.S3;
using DarkPeak.Functional.Storage.Tests.Shared;

namespace DarkPeak.Functional.Storage.S3.Tests;

public sealed class S3ReadFindDeleteShould
{
    // ----- OpenRead

    [Test]
    public async Task Open_an_object_with_its_length_and_last_modified_and_stream_its_bytes()
    {
        using var h = new S3Harness(o => o.BasePrefix = S3Harness.Prefix("base/"));
        var data = ContractStreams.Bytes(200_000);
        h.Fake.Seed("base/docs/a.bin", data);

        await using var content = await h.Store.OpenReadAsync(S3Harness.Key("docs/a.bin")).Ok();

        await Assert.That(content.Info.Key.Value).IsEqualTo("docs/a.bin");
        await Assert.That(content.Info.Length).IsEqualTo(200_000L);
        await Assert.That(content.Info.LastModified).IsGreaterThan(DateTimeOffset.UtcNow.AddMinutes(-5));
        await Assert.That(await ContractStreams.ReadAllAsync(content.Stream)).IsEquivalentTo(data);
        await Assert.That(h.Fake.Of(FakeOperation.GetObject).Single().Key).IsEqualTo("base/docs/a.bin");
    }

    [Test]
    public async Task Report_a_missing_key_as_an_object_not_found_error()
    {
        using var h = new S3Harness();

        var error = await h.Store.OpenReadAsync(S3Harness.Key("nope")).Fails<ObjectContent, NotFoundError>();

        await Assert.That(error.ResourceType).IsEqualTo(StorageErrors.ObjectResourceType);
        await Assert.That(error.ResourceId).IsEqualTo("nope");
        await Assert.That(error.Code).IsEqualTo("NoSuchKey");
    }

    [Test]
    public async Task Report_a_missing_bucket_as_a_scope_not_found_error()
    {
        using var h = new S3Harness(o => o.Bucket = "other-bucket");

        var error = await h.Store.OpenReadAsync(S3Harness.Key("anything")).Fails<ObjectContent, NotFoundError>();

        await Assert.That(error.ResourceType).IsEqualTo("bucket");
        await Assert.That(error.Code).IsEqualTo("NoSuchBucket");
    }

    [Test]
    public async Task Report_a_read_that_breaks_after_the_open_as_a_transient_storage_stream_exception()
    {
        using var h = new S3Harness();
        h.Fake.Intercept = (request, _) =>
        {
            if (request.Operation != FakeOperation.GetObject)
            {
                return Task.FromResult<HttpResponseMessage?>(null);
            }

            var body = new StreamContent(new FailingStream(100, new IOException("connection reset")));
            body.Headers.ContentLength = 100_000;
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = body };
            response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"d41d8cd98f00b204e9800998ecf8427e\"");
            body.Headers.LastModified = DateTimeOffset.UtcNow;
            return Task.FromResult<HttpResponseMessage?>(response);
        };

        await using var content = await h.Store.OpenReadAsync(S3Harness.Key("flaky")).Ok();
        var thrown = await Assert.ThrowsAsync<StorageStreamException>(async () => await ContractStreams.ReadAllAsync(content.Stream));

        var error = thrown!.Error;
        await Assert.That(error.Provider).IsEqualTo("s3");
        await Assert.That(error.IsTransient).IsTrue();
    }

    [Test]
    public async Task Let_the_caller_cancel_an_open_without_turning_it_into_a_failure()
    {
        using var h = new S3Harness();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await h.Store.OpenReadAsync(S3Harness.Key("any"), cts.Token));
    }

    // ----- Find

    [Test]
    public async Task Find_an_existing_object_with_a_head_request()
    {
        using var h = new S3Harness();
        h.Fake.Seed("present", ContractStreams.Bytes(321));

        var found = await h.Store.FindAsync(S3Harness.Key("present")).Ok();

        var info = found.GetValueOrThrow();
        await Assert.That(info.Length).IsEqualTo(321L);
        await Assert.That(h.Fake.Operations.ToArray()).IsEquivalentTo(new[] { "HeadObject" });
    }

    [Test]
    public async Task Find_nothing_for_a_missing_key()
    {
        using var h = new S3Harness();

        var found = await h.Store.FindAsync(S3Harness.Key("absent")).Ok();

        await Assert.That(found.IsNone).IsTrue();
    }

    [Test]
    public async Task Report_forbidden_when_the_head_request_is_refused_as_it_is_for_a_missing_key_without_list_permission()
    {
        using var h = new S3Harness();
        h.Fake.Intercept = (_, _) => Task.FromResult<HttpResponseMessage?>(
            FakeS3.ErrorResponse(HttpStatusCode.Forbidden, "Forbidden", head: true));

        var error = await h.Store.FindAsync(S3Harness.Key("hidden")).Fails<Option<ObjectInfo>, ForbiddenError>();

        await Assert.That(error.Code).IsEqualTo("Forbidden");
    }

    [Test]
    public async Task Find_nothing_when_the_bucket_is_missing_because_a_head_answer_cannot_tell_it_from_a_missing_key()
    {
        using var h = new S3Harness(o => o.Bucket = "other-bucket");

        var found = await h.Store.FindAsync(S3Harness.Key("x")).Ok();

        await Assert.That(found.IsNone).IsTrue();
    }

    // ----- Delete

    [Test]
    public async Task Delete_an_object_and_succeed_again_when_it_is_gone()
    {
        using var h = new S3Harness();
        h.Fake.Seed("gone", [1]);

        await h.Store.DeleteAsync(S3Harness.Key("gone")).Ok();
        await h.Store.DeleteAsync(S3Harness.Key("gone")).Ok();

        await Assert.That(h.Fake.Has("gone")).IsFalse();
    }

    [Test]
    public async Task Delete_only_the_current_object_and_never_name_a_version()
    {
        using var h = new S3Harness();
        h.Fake.Seed("dir", [1]);
        h.Fake.Seed("dir/file", [2]);

        await h.Store.DeleteAsync(S3Harness.Key("dir")).Ok();

        var request = h.Fake.Of(FakeOperation.DeleteObject).Single();
        await Assert.That(request.Param("versionId")).IsNull();
        await Assert.That(h.Fake.Has("dir")).IsFalse();
        await Assert.That(h.Fake.Has("dir/file")).IsTrue();
    }

    [Test]
    public async Task Treat_a_missing_key_answer_to_a_delete_as_success()
    {
        using var h = new S3Harness();
        h.Fake.Intercept = (_, _) => Task.FromResult<HttpResponseMessage?>(
            FakeS3.ErrorResponse(HttpStatusCode.NotFound, "NoSuchKey"));

        await h.Store.DeleteAsync(S3Harness.Key("x")).Ok();
    }

    [Test]
    public async Task Report_a_refused_delete_as_forbidden()
    {
        using var h = new S3Harness();
        h.Fake.Intercept = (_, _) => Task.FromResult<HttpResponseMessage?>(
            FakeS3.ErrorResponse(HttpStatusCode.Forbidden, "AccessDenied", "Access Denied"));

        var error = await h.Store.DeleteAsync(S3Harness.Key("x")).Fails<Unit, ForbiddenError>();

        await Assert.That(error.Code).IsEqualTo("AccessDenied");
    }

    [Test]
    public async Task Report_a_delete_in_a_missing_bucket_as_a_scope_not_found_error()
    {
        using var h = new S3Harness(o => o.Bucket = "other-bucket");

        var error = await h.Store.DeleteAsync(S3Harness.Key("x")).Fails<Unit, NotFoundError>();

        await Assert.That(error.ResourceType).IsEqualTo("bucket");
    }

    [Test]
    public async Task Delete_under_the_base_prefix()
    {
        using var h = new S3Harness(o => o.BasePrefix = S3Harness.Prefix("base/"));
        h.Fake.Seed("base/k", [1]);
        h.Fake.Seed("k", [2]);

        await h.Store.DeleteAsync(S3Harness.Key("k")).Ok();

        await Assert.That(h.Fake.Has("base/k")).IsFalse();
        await Assert.That(h.Fake.Has("k")).IsTrue();
    }
}
