using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Xml.Linq;

namespace DarkPeak.Functional.Storage.AzureBlobs.Tests;

/// <summary>
/// One request the SDK sent to <see cref="FakeBlobService"/>.
/// </summary>
internal sealed record RecordedRequest(
    string Operation,
    string Method,
    string BlobName,
    IReadOnlyDictionary<string, string> Query,
    IReadOnlyDictionary<string, string> Headers,
    long BodyLength)
{
    /// <summary>Gets a header value, or <c>null</c>.</summary>
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// A small in-memory Azure Blob service behind an <see cref="HttpMessageHandler"/>, so the real <c>Azure.Storage.Blobs</c>
/// SDK runs its real pipeline (requests, retries, streaming, XML) against deterministic behavior, with no network and
/// no emulator. It implements what the store uses: Put Blob, Put Block, Put Block List, Get Blob (with ranges and
/// <c>If-Match</c>), Get Blob Properties, Delete Blob, Snapshot Blob and List Blobs, and it records every request.
/// It follows the documented behavior; it is a test double for the store's request logic, not a replacement for
/// Azurite or Azure.
/// </summary>
internal sealed class FakeBlobService : HttpMessageHandler
{
    internal const string ContainerName = "test";

    private readonly object _gate = new();
    private readonly Dictionary<string, FakeBlob> _blobs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, byte[]>> _staged = new(StringComparer.Ordinal);
    private readonly List<RecordedRequest> _requests = [];
    private long _version;
    private int _inFlightBlocks;

    internal static Uri ContainerUri { get; } = new($"https://fakeaccount.blob.core.windows.net/{ContainerName}");

    /// <summary>Gets or sets whether the container exists. When it does not, every request answers <c>ContainerNotFound</c>.</summary>
    public bool ContainerExists { get; set; } = true;

    /// <summary>
    /// Gets or sets a hook that sees each request before the service does. Return a response to answer it instead
    /// (a scripted failure), throw to fail the transport, or return <c>null</c> to let the service handle it.
    /// </summary>
    public Func<RecordedRequest, HttpResponseMessage?>? Interceptor { get; set; }

    /// <summary>Gets or sets a hook awaited after a request is recorded and before it is answered, to hold a request back.</summary>
    public Func<RecordedRequest, Task>? BeforeRespond { get; set; }

    /// <summary>Gets or sets how long each Put Block takes, so concurrency is observable.</summary>
    public TimeSpan BlockDelay { get; set; }

    /// <summary>Gets or sets a count: the next full download's body fails with an I/O error after this many bytes.</summary>
    public int? FailNextDownloadAfterBytes { get; set; }

    /// <summary>Gets the most Put Block requests that were in flight at the same time.</summary>
    public int MaxConcurrentBlocks { get; private set; }

    /// <summary>Gets the largest body of a Put Block, Put Blob or Put Block List request seen.</summary>
    public long LargestUpload { get; private set; }

    /// <summary>Gets a callback run when each Put Block arrives, with the total bytes staged so far in the running upload.</summary>
    public Action<long>? OnBlockStaged { get; set; }

    /// <summary>Gets a copy of every request received, in order.</summary>
    public IReadOnlyList<RecordedRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    /// <summary>Gets the requests that are not listings or lookups, which is to say the ones that can change the service.</summary>
    public IReadOnlyList<RecordedRequest> Writes => [.. Requests.Where(r => r.Method is "PUT" or "DELETE")];

    /// <summary>Gets the commit requests: the ones that publish an object.</summary>
    public IReadOnlyList<RecordedRequest> Commits => [.. Requests.Where(r => r.Operation is "PutBlob" or "PutBlockList")];

    /// <summary>Stores a blob directly, bypassing the SDK.</summary>
    public void Seed(string name, byte[] bytes)
    {
        lock (_gate)
        {
            _blobs[name] = new FakeBlob(bytes, NextEtag(), DateTimeOffset.UtcNow);
        }
    }

    /// <summary>Returns a stored blob's bytes, or <c>null</c>.</summary>
    public byte[]? Read(string name)
    {
        lock (_gate)
        {
            return _blobs.TryGetValue(name, out var blob) ? blob.Bytes : null;
        }
    }

    /// <summary>Gets the names stored, in ordinal order.</summary>
    public IReadOnlyList<string> Names()
    {
        lock (_gate)
        {
            return [.. _blobs.Keys.Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>Gets how many snapshots a blob has.</summary>
    public int SnapshotCount(string name)
    {
        lock (_gate)
        {
            return _blobs.TryGetValue(name, out var blob) ? blob.Snapshots : 0;
        }
    }

    /// <summary>Builds an error response the way the Blob service does.</summary>
    public static HttpResponseMessage Error(HttpStatusCode status, string code, string? message = null, bool hasBody = true)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.TryAddWithoutValidation("x-ms-error-code", code);
        response.Headers.TryAddWithoutValidation("x-ms-request-id", Guid.NewGuid().ToString());
        response.Content = hasBody
            ? new StringContent(
                new XDocument(new XElement("Error", new XElement("Code", code), new XElement("Message", $"{message ?? code}\nRequestId:{Guid.NewGuid()}\nTime:{DateTime.UtcNow:O}"))).ToString(),
                System.Text.Encoding.UTF8,
                "application/xml")
            : new ByteArrayContent([]);
        return response;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var uri = request.RequestUri!;
        var query = ParseQuery(uri.Query);
        var path = Uri.UnescapeDataString(uri.AbsolutePath).TrimStart('/');
        var name = path.StartsWith(ContainerName + "/", StringComparison.Ordinal) ? path[(ContainerName.Length + 1)..] : string.Empty;
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);

        byte[] body = [];
        if (request.Content is not null && request.Method == HttpMethod.Put)
        {
            body = await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }

        var recorded = new RecordedRequest(Classify(request.Method, query, name), request.Method.Method, name, query, headers, body.Length);
        lock (_gate)
        {
            _requests.Add(recorded);
            var isBlockOrBlob = recorded.Operation is "PutBlock" or "PutBlob";
            LargestUpload = isBlockOrBlob ? Math.Max(LargestUpload, body.Length) : LargestUpload;
        }

        if (BeforeRespond is { } before)
        {
            await before(recorded).ConfigureAwait(false);
        }

        if (Interceptor?.Invoke(recorded) is { } scripted)
        {
            return scripted;
        }

        if (!ContainerExists)
        {
            return Error(HttpStatusCode.NotFound, "ContainerNotFound", "The specified container does not exist.", hasBody: request.Method != HttpMethod.Head);
        }

        return recorded.Operation switch
        {
            "PutBlob" => PutBlob(name, body, headers),
            "PutBlock" => await PutBlockAsync(name, query["blockid"], body, cancellationToken).ConfigureAwait(false),
            "PutBlockList" => PutBlockList(name, body, headers),
            "Snapshot" => Snapshot(name),
            "GetBlob" => GetBlob(name, query, headers),
            "GetProperties" => GetProperties(name),
            "DeleteBlob" => DeleteBlob(name, query, headers),
            "ListBlobs" => ListBlobs(query),
            _ => Error(HttpStatusCode.BadRequest, "UnsupportedByFake", $"The fake does not implement {recorded.Operation}."),
        };
    }

    private static string Classify(HttpMethod method, IReadOnlyDictionary<string, string> query, string name)
    {
        query.TryGetValue("comp", out var comp);
        if (query.TryGetValue("restype", out var restype) && restype == "container" && comp == "list")
        {
            return "ListBlobs";
        }

        if (method == HttpMethod.Put)
        {
            return comp switch
            {
                "block" => "PutBlock",
                "blocklist" => "PutBlockList",
                "snapshot" => "Snapshot",
                null => "PutBlob",
                _ => "Unknown",
            };
        }

        if (method == HttpMethod.Get)
        {
            return "GetBlob";
        }

        if (method == HttpMethod.Head)
        {
            return "GetProperties";
        }

        if (method == HttpMethod.Delete)
        {
            return "DeleteBlob";
        }

        return "Unknown";
    }

    private HttpResponseMessage PutBlob(string name, byte[] body, IReadOnlyDictionary<string, string> headers)
    {
        lock (_gate)
        {
            if (Precondition(name, headers) is { } refused)
            {
                return refused;
            }

            var snapshots = _blobs.TryGetValue(name, out var existing) ? existing.SnapshotsById : [];
            _blobs[name] = new FakeBlob(body, NextEtag(), DateTimeOffset.UtcNow) { SnapshotsById = snapshots };
            return Written(_blobs[name]);
        }
    }

    private async Task<HttpResponseMessage> PutBlockAsync(string name, string blockId, byte[] body, CancellationToken cancellationToken)
    {
        var inFlight = Interlocked.Increment(ref _inFlightBlocks);
        try
        {
            lock (_gate)
            {
                MaxConcurrentBlocks = Math.Max(MaxConcurrentBlocks, inFlight);
            }

            if (BlockDelay > TimeSpan.Zero)
            {
                await Task.Delay(BlockDelay, cancellationToken).ConfigureAwait(false);
            }

            long stagedBytes;
            lock (_gate)
            {
                if (!_staged.TryGetValue(name, out var blocks))
                {
                    _staged[name] = blocks = new Dictionary<string, byte[]>(StringComparer.Ordinal);
                }

                blocks[blockId] = body;
                stagedBytes = blocks.Values.Sum(b => (long)b.Length);
            }

            OnBlockStaged?.Invoke(stagedBytes);
            var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new ByteArrayContent([]) };
            response.Headers.TryAddWithoutValidation("x-ms-request-server-encrypted", "true");
            return response;
        }
        finally
        {
            Interlocked.Decrement(ref _inFlightBlocks);
        }
    }

    private HttpResponseMessage PutBlockList(string name, byte[] body, IReadOnlyDictionary<string, string> headers)
    {
        lock (_gate)
        {
            if (Precondition(name, headers) is { } refused)
            {
                return refused;
            }

            var ids = XDocument.Load(new MemoryStream(body)).Root!.Elements().Select(e => e.Value).ToList();
            _staged.TryGetValue(name, out var blocks);
            using var assembled = new MemoryStream();
            foreach (var id in ids)
            {
                if (blocks is null || !blocks.TryGetValue(id, out var block))
                {
                    return Error(HttpStatusCode.BadRequest, "InvalidBlockList", "The specified block list is invalid.");
                }

                assembled.Write(block);
            }

            var snapshots = _blobs.TryGetValue(name, out var existing) ? existing.SnapshotsById : [];
            _blobs[name] = new FakeBlob(assembled.ToArray(), NextEtag(), DateTimeOffset.UtcNow) { SnapshotsById = snapshots };
            _staged.Remove(name);
            return Written(_blobs[name]);
        }
    }

    private HttpResponseMessage Snapshot(string name)
    {
        lock (_gate)
        {
            if (!_blobs.TryGetValue(name, out var blob))
            {
                return Error(HttpStatusCode.NotFound, "BlobNotFound", "The specified blob does not exist.");
            }

            var id = DateTimeOffset.UtcNow.AddTicks(blob.Snapshots).UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
            blob.SnapshotsById[id] = new FakeBlob(blob.Bytes, blob.ETag, blob.Modified);
            var response = Written(blob);
            response.Headers.TryAddWithoutValidation("x-ms-snapshot", id);
            return response;
        }
    }

    private HttpResponseMessage GetBlob(string name, IReadOnlyDictionary<string, string> query, IReadOnlyDictionary<string, string> headers)
    {
        FakeBlob blob;
        lock (_gate)
        {
            if (!_blobs.TryGetValue(name, out blob!))
            {
                return Error(HttpStatusCode.NotFound, "BlobNotFound", "The specified blob does not exist.");
            }

            if (query.TryGetValue("snapshot", out var snapshot) && !blob.SnapshotsById.TryGetValue(snapshot, out blob!))
            {
                return Error(HttpStatusCode.NotFound, "BlobNotFound", "The specified blob does not exist.");
            }
        }

        if (headers.TryGetValue("If-Match", out var ifMatch) && ifMatch != blob.ETag)
        {
            return Error(HttpStatusCode.PreconditionFailed, "ConditionNotMet", "The condition specified using HTTP conditional header(s) is not met.");
        }

        var range = headers.TryGetValue("x-ms-range", out var xr) ? xr : headers.GetValueOrDefault("Range");
        var start = 0L;
        var end = blob.Bytes.Length - 1L;
        var status = HttpStatusCode.OK;
        if (range is not null && range.StartsWith("bytes=", StringComparison.Ordinal))
        {
            var parts = range["bytes=".Length..].Split('-');
            start = long.Parse(parts[0], CultureInfo.InvariantCulture);
            if (parts[1].Length > 0)
            {
                end = Math.Min(end, long.Parse(parts[1], CultureInfo.InvariantCulture));
            }

            status = HttpStatusCode.PartialContent;
        }

        var length = Math.Max(0, end - start + 1);
        Stream content = new MemoryStream(blob.Bytes, (int)start, (int)length, writable: false);
        if (status == HttpStatusCode.OK && FailNextDownloadAfterBytes is { } failAfter)
        {
            FailNextDownloadAfterBytes = null;
            content = new BrokenStream(content, failAfter);
        }

        var response = new HttpResponseMessage(status) { Content = new StreamContent(content) };
        Describe(response, blob);
        response.Content.Headers.ContentLength = length;
        if (status == HttpStatusCode.PartialContent)
        {
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, blob.Bytes.Length);
        }

        response.Headers.AcceptRanges.Add("bytes");
        return response;
    }

    private HttpResponseMessage GetProperties(string name)
    {
        lock (_gate)
        {
            if (!_blobs.TryGetValue(name, out var blob))
            {
                return Error(HttpStatusCode.NotFound, "BlobNotFound", hasBody: false);
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            Describe(response, blob);
            response.Content.Headers.ContentLength = blob.Bytes.Length;
            return response;
        }
    }

    private HttpResponseMessage DeleteBlob(string name, IReadOnlyDictionary<string, string> query, IReadOnlyDictionary<string, string> headers)
    {
        lock (_gate)
        {
            if (!_blobs.TryGetValue(name, out var blob))
            {
                return Error(HttpStatusCode.NotFound, "BlobNotFound", "The specified blob does not exist.");
            }

            if (query.TryGetValue("snapshot", out var snapshot))
            {
                return blob.SnapshotsById.Remove(snapshot)
                    ? new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new ByteArrayContent([]) }
                    : Error(HttpStatusCode.NotFound, "BlobNotFound", "The specified blob does not exist.");
            }

            switch (headers.GetValueOrDefault("x-ms-delete-snapshots"))
            {
                case null when blob.Snapshots > 0:
                    return Error(HttpStatusCode.Conflict, "SnapshotsPresent", "This operation is not permitted because the blob has snapshots.");
                case "only":
                    blob.SnapshotsById.Clear();
                    break;
                default:
                    _blobs.Remove(name);
                    break;
            }

            return new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new ByteArrayContent([]) };
        }
    }

    private HttpResponseMessage ListBlobs(IReadOnlyDictionary<string, string> query)
    {
        var prefix = query.GetValueOrDefault("prefix") ?? string.Empty;
        var marker = query.GetValueOrDefault("marker");
        var max = query.TryGetValue("maxresults", out var m) ? int.Parse(m, CultureInfo.InvariantCulture) : 5000;
        List<KeyValuePair<string, FakeBlob>> matching;
        lock (_gate)
        {
            matching = [.. _blobs.Where(b => b.Key.StartsWith(prefix, StringComparison.Ordinal))
                .Where(b => string.IsNullOrEmpty(marker) || string.CompareOrdinal(b.Key, marker) >= 0)
                .OrderBy(b => b.Key, StringComparer.Ordinal)];
        }

        var page = matching.Take(max).ToList();
        var next = matching.Count > page.Count ? matching[page.Count].Key : string.Empty;
        var blobs = new XElement("Blobs", page.Select(b => new XElement("Blob",
            new XElement("Name", b.Key),
            new XElement("Properties",
                new XElement("Creation-Time", b.Value.Modified.ToString("R", CultureInfo.InvariantCulture)),
                new XElement("Last-Modified", b.Value.Modified.ToString("R", CultureInfo.InvariantCulture)),
                new XElement("Etag", b.Value.ETag.Trim('"')),
                new XElement("Content-Length", b.Value.Bytes.Length),
                new XElement("Content-Type", "application/octet-stream"),
                new XElement("BlobType", "BlockBlob"),
                new XElement("LeaseStatus", "unlocked"),
                new XElement("LeaseState", "available"),
                new XElement("ServerEncrypted", "true")))));
        var document = new XDocument(new XElement(
            "EnumerationResults",
            new XAttribute("ServiceEndpoint", "https://fakeaccount.blob.core.windows.net/"),
            new XAttribute("ContainerName", ContainerName),
            new XElement("Prefix", prefix),
            new XElement("MaxResults", max),
            blobs,
            new XElement("NextMarker", next)));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(document.ToString(), System.Text.Encoding.UTF8, "application/xml"),
        };
    }

    // Create-only and If-Match, as the service evaluates them for the commit request. Called with the lock held.
    private HttpResponseMessage? Precondition(string name, IReadOnlyDictionary<string, string> headers)
    {
        var exists = _blobs.ContainsKey(name);
        if (headers.GetValueOrDefault("If-None-Match") == "*" && exists)
        {
            return Error(HttpStatusCode.Conflict, "BlobAlreadyExists", "The specified blob already exists.");
        }

        if (headers.TryGetValue("If-Match", out var ifMatch) && (!exists || _blobs[name].ETag != ifMatch))
        {
            return Error(HttpStatusCode.PreconditionFailed, "ConditionNotMet", "The condition specified using HTTP conditional header(s) is not met.");
        }

        return null;
    }

    private static HttpResponseMessage Written(FakeBlob blob)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Created) { Content = new ByteArrayContent([]) };
        response.Headers.ETag = new EntityTagHeaderValue(blob.ETag);
        response.Content.Headers.LastModified = blob.Modified;
        response.Headers.TryAddWithoutValidation("x-ms-request-server-encrypted", "true");
        return response;
    }

    private static void Describe(HttpResponseMessage response, FakeBlob blob)
    {
        response.Headers.ETag = new EntityTagHeaderValue(blob.ETag);
        response.Content.Headers.LastModified = blob.Modified;
        response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        response.Headers.TryAddWithoutValidation("x-ms-blob-type", "BlockBlob");
        response.Headers.TryAddWithoutValidation("x-ms-lease-status", "unlocked");
        response.Headers.TryAddWithoutValidation("x-ms-lease-state", "available");
        response.Headers.TryAddWithoutValidation("x-ms-server-encrypted", "true");
    }

    private string NextEtag() => $"\"0x{Interlocked.Increment(ref _version):X16}\"";

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var parts = pair.Split('=', 2);
            result[Uri.UnescapeDataString(parts[0])] = parts.Length > 1 ? Uri.UnescapeDataString(parts[1].Replace('+', ' ')) : string.Empty;
        }

        return result;
    }

    private sealed class FakeBlob(byte[] bytes, string etag, DateTimeOffset modified)
    {
        public byte[] Bytes { get; } = bytes;

        public string ETag { get; } = etag;

        public DateTimeOffset Modified { get; } = modified;

        // A snapshot keeps the blob as it was, whatever happens to the base blob afterwards.
        public Dictionary<string, FakeBlob> SnapshotsById { get; init; } = [];

        public int Snapshots => SnapshotsById.Count;
    }

    // Serves some bytes, then fails like a connection that was reset.
    private sealed class BrokenStream(Stream inner, int failAfter) : Stream
    {
        private int _served;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_served >= failAfter)
            {
                throw new IOException("The connection was reset.");
            }

            var read = inner.Read(buffer[..Math.Min(buffer.Length, failAfter - _served)]);
            _served += read;
            return read;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
