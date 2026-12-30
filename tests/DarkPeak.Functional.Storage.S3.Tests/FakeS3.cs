using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Amazon.Runtime;
using Amazon.S3;

namespace DarkPeak.Functional.Storage.S3.Tests;

internal enum FakeOperation
{
    Unknown,
    PutObject,
    GetObject,
    HeadObject,
    DeleteObject,
    ListObjects,
    ListMultipartUploads,
    InitiateMultipart,
    UploadPart,
    CompleteMultipart,
    AbortMultipart,
}

/// <summary>One request the fake received, with the body already read where there was one.</summary>
internal sealed class FakeRequest
{
    public required FakeOperation Operation { get; init; }

    public required string Method { get; init; }

    public required string Bucket { get; init; }

    /// <summary>The object name as S3 sees it, URL-decoded; empty for a bucket-level request.</summary>
    public required string Key { get; init; }

    public required IReadOnlyDictionary<string, string> Query { get; init; }

    public required IReadOnlyDictionary<string, string> Headers { get; init; }

    /// <summary>The bytes of the body, after removing the <c>aws-chunked</c> framing.</summary>
    public long BodyLength { get; set; }

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;

    public string? Param(string name) => Query.TryGetValue(name, out var value) ? value : null;

    public override string ToString() => $"{Operation} {Key}";
}

/// <summary>
/// A stateful, in-process Amazon S3 that speaks the HTTP protocol to the real AWS SDK client: path-style requests,
/// <c>aws-chunked</c> bodies, <c>If-None-Match</c> on <c>PutObject</c> and <c>CompleteMultipartUpload</c>, multipart
/// uploads with their part and checksum rules, paged <c>ListObjectsV2</c> with URL encoding, and S3 error bodies. It
/// exists so the store's requests and its handling of responses are tested against the real SDK without a network. It
/// is not an emulator qualification: only a real S3-compatible endpoint can show that.
/// </summary>
internal sealed class FakeS3
{
    public const string DefaultBucket = "fake-bucket";

    private readonly object _gate = new();
    private readonly SortedDictionary<string, StoredObject> _objects = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Upload> _uploads = new(StringComparer.Ordinal);
    private readonly List<FakeRequest> _requests = [];
    private long _bodyBytes;
    private int _uploadCounter;

    public string Bucket { get; init; } = DefaultBucket;

    /// <summary>The smallest part S3 accepts for all parts but the last; lower it to drive multipart with small objects.</summary>
    public long MinPartSize { get; set; } = 5L * 1024 * 1024;

    /// <summary>Whether listings honor <c>encoding-type=url</c>. Some S3-compatible services ignore it.</summary>
    public bool HonorsEncodingType { get; set; } = true;

    /// <summary>Whether bodies are kept. Turn it off to push a lot of data through without holding it.</summary>
    public bool RetainBodies { get; set; } = true;

    /// <summary>Called for every request before it is handled. Return a response to answer it instead, throw to fail the connection.</summary>
    public Func<FakeRequest, CancellationToken, Task<HttpResponseMessage?>>? Intercept { get; set; }

    /// <summary>Called with the running total each time the fake reads request body bytes.</summary>
    public Action<long>? OnBodyBytes { get; set; }

    public long TotalBodyBytes => Interlocked.Read(ref _bodyBytes);

    public IReadOnlyList<FakeRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return [.. _requests];
            }
        }
    }

    public IReadOnlyList<FakeRequest> Of(FakeOperation operation) => [.. Requests.Where(r => r.Operation == operation)];

    public IReadOnlyList<string> Operations => [.. Requests.Select(r => r.Operation.ToString())];

    public IReadOnlyList<string> Names
    {
        get
        {
            lock (_gate)
            {
                return [.. _objects.Keys];
            }
        }
    }

    public IReadOnlyList<string> OpenUploads
    {
        get
        {
            lock (_gate)
            {
                return [.. _uploads.Keys];
            }
        }
    }

    public bool Has(string name)
    {
        lock (_gate)
        {
            return _objects.ContainsKey(name);
        }
    }

    public byte[]? Bytes(string name)
    {
        lock (_gate)
        {
            return _objects.TryGetValue(name, out var stored) ? stored.Data : null;
        }
    }

    public long? LengthOf(string name)
    {
        lock (_gate)
        {
            return _objects.TryGetValue(name, out var stored) ? stored.Length : null;
        }
    }

    /// <summary>Puts an object in the bucket directly, without a request, as if something else had written it.</summary>
    public void Seed(string name, byte[]? data = null)
    {
        data ??= [];
        lock (_gate)
        {
            _objects[name] = new StoredObject(data, data.Length, Quote(Convert.ToHexStringLower(MD5.HashData(data))), DateTimeOffset.UtcNow);
        }
    }

    public AmazonS3Client CreateClient(Action<AmazonS3Config>? configure = null)
    {
        var config = new AmazonS3Config
        {
            ServiceURL = "https://s3.fake.test",
            ForcePathStyle = true,
            MaxErrorRetry = 0,
            HttpClientFactory = new FakeHttpClientFactory(this),
        };
        configure?.Invoke(config);
        return new AmazonS3Client(new BasicAWSCredentials("AKIAFAKEKEY", "fake-secret"), config);
    }

    public static HttpResponseMessage ErrorResponse(HttpStatusCode status, string code, string? message = null, bool head = false)
    {
        var response = new HttpResponseMessage(status);
        response.Headers.TryAddWithoutValidation("x-amz-request-id", "FAKEREQUEST");
        if (!head)
        {
            var xml = new XDocument(
                new XElement(
                    "Error",
                    new XElement("Code", code),
                    new XElement("Message", message ?? code),
                    new XElement("RequestId", "FAKEREQUEST"),
                    new XElement("HostId", "fakehost")));
            response.Content = new StringContent(xml.ToString(), Encoding.UTF8, "application/xml");
        }

        return response;
    }

    internal async Task<HttpResponseMessage> HandleAsync(HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var request = Parse(message);
        lock (_gate)
        {
            _requests.Add(request);
        }

        if (Intercept is { } intercept && await intercept(request, cancellationToken).ConfigureAwait(false) is { } injected)
        {
            return injected;
        }

        var head = request.Method == "HEAD";
        if (request.Bucket != Bucket)
        {
            return ErrorResponse(HttpStatusCode.NotFound, "NoSuchBucket", head: head);
        }

        if (request.Header("If-None-Match") is not null
            && request.Operation is not (FakeOperation.PutObject or FakeOperation.CompleteMultipart))
        {
            return ErrorResponse(HttpStatusCode.NotImplemented, "NotImplemented", "A conditional header is not supported on this operation.");
        }

        return request.Operation switch
        {
            FakeOperation.PutObject => await PutObjectAsync(request, message, cancellationToken).ConfigureAwait(false),
            FakeOperation.GetObject => GetObject(request),
            FakeOperation.HeadObject => HeadObject(request),
            FakeOperation.DeleteObject => DeleteObject(request),
            FakeOperation.ListObjects => ListObjects(request),
            FakeOperation.ListMultipartUploads => ListMultipartUploads(request),
            FakeOperation.InitiateMultipart => Initiate(request),
            FakeOperation.UploadPart => await UploadPartAsync(request, message, cancellationToken).ConfigureAwait(false),
            FakeOperation.CompleteMultipart => await CompleteAsync(request, message, cancellationToken).ConfigureAwait(false),
            FakeOperation.AbortMultipart => Abort(request),
            _ => ErrorResponse(HttpStatusCode.NotImplemented, "NotImplemented"),
        };
    }

    // ----- Parsing

    private static FakeRequest Parse(HttpRequestMessage message)
    {
        var uri = message.RequestUri!;
        var path = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/'));
        var slash = path.IndexOf('/');
        var bucket = slash < 0 ? path : path[..slash];
        var key = slash < 0 ? string.Empty : path[(slash + 1)..];

        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var equals = pair.IndexOf('=');
            var name = Uri.UnescapeDataString(equals < 0 ? pair : pair[..equals]);
            query[name] = equals < 0 ? string.Empty : Uri.UnescapeDataString(pair[(equals + 1)..]);
        }

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var header in message.Headers)
        {
            headers[header.Key] = string.Join(",", header.Value);
        }

        if (message.Content is not null)
        {
            foreach (var header in message.Content.Headers)
            {
                headers[header.Key] = string.Join(",", header.Value);
            }
        }

        var method = message.Method.Method;
        var operation = (method, key.Length == 0) switch
        {
            ("GET", true) when query.ContainsKey("uploads") => FakeOperation.ListMultipartUploads,
            ("GET", true) => FakeOperation.ListObjects,
            ("GET", false) => FakeOperation.GetObject,
            ("HEAD", false) => FakeOperation.HeadObject,
            ("PUT", false) when query.ContainsKey("uploadId") && query.ContainsKey("partNumber") => FakeOperation.UploadPart,
            ("PUT", false) => FakeOperation.PutObject,
            ("POST", false) when query.ContainsKey("uploads") => FakeOperation.InitiateMultipart,
            ("POST", false) when query.ContainsKey("uploadId") => FakeOperation.CompleteMultipart,
            ("DELETE", false) when query.ContainsKey("uploadId") => FakeOperation.AbortMultipart,
            ("DELETE", false) => FakeOperation.DeleteObject,
            _ => FakeOperation.Unknown,
        };

        return new FakeRequest
        {
            Operation = operation,
            Method = method,
            Bucket = bucket,
            Key = key,
            Query = query,
            Headers = headers,
        };
    }

    // ----- Objects

    private async Task<HttpResponseMessage> PutObjectAsync(FakeRequest request, HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(request, message, cancellationToken).ConfigureAwait(false);
        if (body.Error is { } error)
        {
            return error;
        }

        lock (_gate)
        {
            if (request.Header("If-None-Match") == "*" && _objects.ContainsKey(request.Key))
            {
                return ErrorResponse(HttpStatusCode.PreconditionFailed, "PreconditionFailed", "At least one of the pre-conditions you specified did not hold.");
            }

            _objects[request.Key] = new StoredObject(body.Data, body.Length, body.ETag, DateTimeOffset.UtcNow);
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("ETag", body.ETag);
        return response;
    }

    private HttpResponseMessage GetObject(FakeRequest request)
    {
        StoredObject? stored;
        lock (_gate)
        {
            _objects.TryGetValue(request.Key, out stored);
        }

        if (stored is null)
        {
            return ErrorResponse(HttpStatusCode.NotFound, "NoSuchKey", "The specified key does not exist.");
        }

        if (stored.Data is null)
        {
            return ErrorResponse(HttpStatusCode.NotImplemented, "NotImplemented", "The body was not retained.");
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(stored.Data) };
        response.Content.Headers.LastModified = stored.LastModified;
        response.Content.Headers.ContentType = new("application/octet-stream");
        response.Headers.TryAddWithoutValidation("ETag", stored.ETag);
        return response;
    }

    private HttpResponseMessage HeadObject(FakeRequest request)
    {
        StoredObject? stored;
        lock (_gate)
        {
            _objects.TryGetValue(request.Key, out stored);
        }

        if (stored is null)
        {
            return ErrorResponse(HttpStatusCode.NotFound, "NoSuchKey", head: true);
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
        response.Content.Headers.ContentLength = stored.Length;
        response.Content.Headers.LastModified = stored.LastModified;
        response.Headers.TryAddWithoutValidation("ETag", stored.ETag);
        return response;
    }

    private HttpResponseMessage DeleteObject(FakeRequest request)
    {
        lock (_gate)
        {
            _objects.Remove(request.Key);
        }

        return new HttpResponseMessage(HttpStatusCode.NoContent);
    }

    // ----- Listing

    private HttpResponseMessage ListObjects(FakeRequest request)
    {
        var prefix = request.Param("prefix") ?? string.Empty;
        var maxKeys = int.TryParse(request.Param("max-keys"), out var parsed) ? Math.Min(parsed, 1000) : 1000;
        var after = request.Param("continuation-token") is { Length: > 0 } token
            ? Encoding.UTF8.GetString(Convert.FromBase64String(token))
            : null;
        var encode = HonorsEncodingType && request.Param("encoding-type") == "url";

        List<KeyValuePair<string, StoredObject>> page;
        bool truncated;
        lock (_gate)
        {
            var matching = _objects
                .Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal)
                    && (after is null || string.CompareOrdinal(pair.Key, after) > 0))
                .Take(maxKeys + 1)
                .ToList();
            truncated = matching.Count > maxKeys;
            page = matching.Take(maxKeys).ToList();
        }

        XNamespace ns = "http://s3.amazonaws.com/doc/2006-03-01/";
        var root = new XElement(
            ns + "ListBucketResult",
            new XElement(ns + "Name", Bucket),
            new XElement(ns + "Prefix", encode ? UrlEncode(prefix) : prefix),
            new XElement(ns + "KeyCount", page.Count),
            new XElement(ns + "MaxKeys", maxKeys));
        if (encode)
        {
            root.Add(new XElement(ns + "EncodingType", "url"));
        }

        root.Add(new XElement(ns + "IsTruncated", truncated ? "true" : "false"));
        if (truncated)
        {
            root.Add(new XElement(ns + "NextContinuationToken", Convert.ToBase64String(Encoding.UTF8.GetBytes(page[^1].Key))));
        }

        foreach (var (name, stored) in page)
        {
            root.Add(new XElement(
                ns + "Contents",
                new XElement(ns + "Key", encode ? UrlEncode(name) : name),
                new XElement(ns + "LastModified", stored.LastModified.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ")),
                new XElement(ns + "ETag", stored.ETag),
                new XElement(ns + "Size", stored.Length),
                new XElement(ns + "StorageClass", "STANDARD")));
        }

        return Xml(root);
    }

    // S3 encodes listed keys as form data: a space is a plus sign, a slash stays, everything else outside the
    // unreserved set is percent-encoded.
    private static string UrlEncode(string value)
    {
        var builder = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(value))
        {
            var c = (char)b;
            if (c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '-' or '_' or '.' or '~' or '/')
            {
                builder.Append(c);
            }
            else if (c == ' ')
            {
                builder.Append('+');
            }
            else
            {
                builder.Append('%').Append(b.ToString("X2"));
            }
        }

        return builder.ToString();
    }

    private HttpResponseMessage ListMultipartUploads(FakeRequest request)
    {
        var prefix = request.Param("prefix") ?? string.Empty;
        List<KeyValuePair<string, Upload>> open;
        lock (_gate)
        {
            open = _uploads
                .Where(pair => pair.Value.Key.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(pair => pair.Value.Key, StringComparer.Ordinal)
                .ToList();
        }

        XNamespace ns = "http://s3.amazonaws.com/doc/2006-03-01/";
        var root = new XElement(
            ns + "ListMultipartUploadsResult",
            new XElement(ns + "Bucket", Bucket),
            new XElement(ns + "Prefix", prefix),
            new XElement(ns + "MaxUploads", 1000),
            new XElement(ns + "IsTruncated", "false"));
        foreach (var (uploadId, upload) in open)
        {
            root.Add(new XElement(
                ns + "Upload",
                new XElement(ns + "Key", upload.Key),
                new XElement(ns + "UploadId", uploadId),
                new XElement(ns + "Initiated", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ss.fffZ"))));
        }

        return Xml(root);
    }

    // ----- Multipart

    private HttpResponseMessage Initiate(FakeRequest request)
    {
        var uploadId = $"upload-{Interlocked.Increment(ref _uploadCounter)}";
        var algorithm = request.Header("x-amz-checksum-algorithm");
        lock (_gate)
        {
            _uploads[uploadId] = new Upload(request.Key, algorithm);
        }

        XNamespace ns = "http://s3.amazonaws.com/doc/2006-03-01/";
        var response = Xml(new XElement(
            ns + "InitiateMultipartUploadResult",
            new XElement(ns + "Bucket", Bucket),
            new XElement(ns + "Key", request.Key),
            new XElement(ns + "UploadId", uploadId)));
        if (algorithm is not null)
        {
            response.Headers.TryAddWithoutValidation("x-amz-checksum-algorithm", algorithm);
        }

        return response;
    }

    private async Task<HttpResponseMessage> UploadPartAsync(FakeRequest request, HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var uploadId = request.Param("uploadId")!;
        Upload? upload;
        lock (_gate)
        {
            _uploads.TryGetValue(uploadId, out upload);
        }

        if (upload is null || upload.Key != request.Key)
        {
            return ErrorResponse(HttpStatusCode.NotFound, NoSuchUpload, "The specified multipart upload does not exist.");
        }

        var body = await ReadBodyAsync(request, message, cancellationToken).ConfigureAwait(false);
        if (body.Error is { } error)
        {
            return error;
        }

        if (!int.TryParse(request.Param("partNumber"), out var number) || number is < 1 or > 10_000)
        {
            return ErrorResponse(HttpStatusCode.BadRequest, "InvalidArgument", "Part number must be an integer between 1 and 10000.");
        }

        lock (_gate)
        {
            if (!_uploads.ContainsKey(uploadId))
            {
                return ErrorResponse(HttpStatusCode.NotFound, NoSuchUpload, "The specified multipart upload does not exist.");
            }

            upload.Parts[number] = new Part(body.Data, body.Length, body.ETag, body.Crc32);
        }

        var response = new HttpResponseMessage(HttpStatusCode.OK);
        response.Headers.TryAddWithoutValidation("ETag", body.ETag);
        if (upload.ChecksumAlgorithm == "CRC32")
        {
            response.Headers.TryAddWithoutValidation("x-amz-checksum-crc32", body.Crc32);
        }

        return response;
    }

    private async Task<HttpResponseMessage> CompleteAsync(FakeRequest request, HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var xml = XDocument.Parse(await message.Content!.ReadAsStringAsync(cancellationToken).ConfigureAwait(false));
        var requested = xml.Root!.Elements()
            .Where(e => e.Name.LocalName == "Part")
            .Select(e => (
                Number: int.Parse(Child(e, "PartNumber")!),
                ETag: Child(e, "ETag"),
                Crc32: Child(e, "ChecksumCRC32")))
            .ToList();

        var uploadId = request.Param("uploadId")!;
        lock (_gate)
        {
            if (!_uploads.TryGetValue(uploadId, out var upload) || upload.Key != request.Key)
            {
                return ErrorResponse(HttpStatusCode.NotFound, NoSuchUpload, "The specified multipart upload does not exist.");
            }

            if (requested.Count == 0)
            {
                return ErrorResponse(HttpStatusCode.BadRequest, "MalformedXML", "You must specify at least one part.");
            }

            var previous = 0;
            var data = new MemoryStream();
            var etags = new List<byte>();
            var retain = true;
            foreach (var (part, index) in requested.Select((part, index) => (part, index)))
            {
                if (part.Number <= previous)
                {
                    return ErrorResponse(HttpStatusCode.BadRequest, "InvalidPartOrder", "The list of parts was not in ascending order.");
                }

                previous = part.Number;
                if (!upload.Parts.TryGetValue(part.Number, out var stored) || Unquote(part.ETag) != Unquote(stored.ETag))
                {
                    return ErrorResponse(HttpStatusCode.BadRequest, "InvalidPart", "One or more of the specified parts could not be found or the ETag did not match.");
                }

                if (index < requested.Count - 1 && stored.Length < MinPartSize)
                {
                    return ErrorResponse(HttpStatusCode.BadRequest, "EntityTooSmall", "Your proposed upload is smaller than the minimum allowed object size.");
                }

                if (upload.ChecksumAlgorithm == "CRC32" && part.Crc32 is null)
                {
                    return ErrorResponse(
                        HttpStatusCode.BadRequest,
                        "InvalidRequest",
                        "The upload was created using a crc32 checksum. The complete request must include the checksum for each part.");
                }

                if (part.Crc32 is not null && part.Crc32 != stored.Crc32)
                {
                    return ErrorResponse(HttpStatusCode.BadRequest, "InvalidPart", "The checksum of a part did not match.");
                }

                retain &= stored.Data is not null;
                if (stored.Data is not null)
                {
                    data.Write(stored.Data);
                }

                etags.AddRange(Convert.FromHexString(Unquote(stored.ETag)));
            }

            if (request.Header("If-None-Match") == "*" && _objects.ContainsKey(request.Key))
            {
                return ErrorResponse(HttpStatusCode.PreconditionFailed, "PreconditionFailed", "At least one of the pre-conditions you specified did not hold.");
            }

            var etag = Quote($"{Convert.ToHexStringLower(MD5.HashData([.. etags]))}-{requested.Count}");
            var length = requested.Sum(part => upload.Parts[part.Number].Length);
            _objects[request.Key] = new StoredObject(retain ? data.ToArray() : null, length, etag, DateTimeOffset.UtcNow);
            _uploads.Remove(uploadId);

            XNamespace ns = "http://s3.amazonaws.com/doc/2006-03-01/";
            return Xml(new XElement(
                ns + "CompleteMultipartUploadResult",
                new XElement(ns + "Location", $"https://s3.fake.test/{Bucket}/{request.Key}"),
                new XElement(ns + "Bucket", Bucket),
                new XElement(ns + "Key", request.Key),
                new XElement(ns + "ETag", etag)));
        }
    }

    private HttpResponseMessage Abort(FakeRequest request)
    {
        lock (_gate)
        {
            return _uploads.Remove(request.Param("uploadId")!)
                ? new HttpResponseMessage(HttpStatusCode.NoContent)
                : ErrorResponse(HttpStatusCode.NotFound, NoSuchUpload, "The specified multipart upload does not exist.");
        }
    }

    private const string NoSuchUpload = "NoSuchUpload";

    private static string? Child(XElement element, string name) =>
        element.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;

    // ----- Bodies

    private async Task<Body> ReadBodyAsync(FakeRequest request, HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var content = message.Content ?? throw new InvalidOperationException("The request has no body.");
        await using var input = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var chunked = request.Header("Content-Encoding")?.Contains("aws-chunked", StringComparison.OrdinalIgnoreCase) == true
            || request.Header("x-amz-content-sha256")?.StartsWith("STREAMING-", StringComparison.Ordinal) == true;

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        var crc = new Crc32();
        var retained = RetainBodies ? new MemoryStream() : null;
        long length = 0;
        var trailers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        void Sink(ReadOnlySpan<byte> bytes)
        {
            md5.AppendData(bytes);
            crc.Append(bytes);
            retained?.Write(bytes);
            length += bytes.Length;
            var total = Interlocked.Add(ref _bodyBytes, bytes.Length);
            OnBodyBytes?.Invoke(total);
        }

        var reader = new BufferedReader(input);
        if (chunked)
        {
            await DecodeChunksAsync(reader, Sink, trailers, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var buffer = new byte[16 * 1024];
            int read;
            while ((read = await reader.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                Sink(buffer.AsSpan(0, read));
            }
        }

        request.BodyLength = length;
        var expected = request.Header("x-amz-decoded-content-length") ?? request.Header("Content-Length");
        if (expected is not null && long.Parse(expected) != length)
        {
            return new Body(ErrorResponse(HttpStatusCode.BadRequest, "IncompleteBody", "You did not provide the number of bytes specified by the Content-Length HTTP header."));
        }

        var crc32 = crc.ToBase64();
        var claimed = trailers.GetValueOrDefault("x-amz-checksum-crc32") ?? request.Header("x-amz-checksum-crc32");
        if (claimed is not null && claimed != crc32)
        {
            return new Body(ErrorResponse(HttpStatusCode.BadRequest, "BadDigest", "The CRC32 you specified did not match the calculated checksum."));
        }

        var etag = Quote(Convert.ToHexStringLower(md5.GetHashAndReset()));
        return new Body(null) { Data = retained?.ToArray(), Length = length, ETag = etag, Crc32 = crc32 };
    }

    private static async Task DecodeChunksAsync(
        BufferedReader reader, SinkAction sink, Dictionary<string, string> trailers, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var header = await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false)
                ?? throw new IOException("The chunked body ended before its last chunk.");
            var semicolon = header.IndexOf(';');
            var size = Convert.ToInt64(semicolon < 0 ? header : header[..semicolon], 16);
            if (size == 0)
            {
                while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { Length: > 0 } trailer)
                {
                    var colon = trailer.IndexOf(':');
                    if (colon > 0)
                    {
                        trailers[trailer[..colon].Trim()] = trailer[(colon + 1)..].Trim();
                    }
                }

                return;
            }

            for (var remaining = size; remaining > 0;)
            {
                var read = await reader.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    throw new IOException("The chunked body ended inside a chunk.");
                }

                sink(buffer.AsSpan(0, read));
                remaining -= read;
            }

            await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private delegate void SinkAction(ReadOnlySpan<byte> bytes);

    private sealed class BufferedReader(Stream inner)
    {
        private readonly byte[] _buffer = new byte[16 * 1024];
        private int _position;
        private int _length;

        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken)
        {
            if (_position == _length && !await FillAsync(cancellationToken).ConfigureAwait(false))
            {
                return 0;
            }

            var count = Math.Min(destination.Length, _length - _position);
            _buffer.AsMemory(_position, count).CopyTo(destination);
            _position += count;
            return count;
        }

        // A line without its CR LF; null at the end of the stream.
        public async ValueTask<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            var line = new List<byte>();
            while (true)
            {
                if (_position == _length && !await FillAsync(cancellationToken).ConfigureAwait(false))
                {
                    return line.Count == 0 ? null : Encoding.ASCII.GetString([.. line]);
                }

                var value = _buffer[_position++];
                if (value == (byte)'\n')
                {
                    if (line.Count > 0 && line[^1] == (byte)'\r')
                    {
                        line.RemoveAt(line.Count - 1);
                    }

                    return Encoding.ASCII.GetString([.. line]);
                }

                line.Add(value);
            }
        }

        private async ValueTask<bool> FillAsync(CancellationToken cancellationToken)
        {
            _length = await inner.ReadAsync(_buffer, cancellationToken).ConfigureAwait(false);
            _position = 0;
            return _length > 0;
        }
    }

    private sealed class Body(HttpResponseMessage? error)
    {
        public HttpResponseMessage? Error { get; } = error;

        public byte[]? Data { get; init; }

        public long Length { get; init; }

        public string ETag { get; init; } = string.Empty;

        public string Crc32 { get; init; } = string.Empty;
    }

    // ----- Helpers

    private static HttpResponseMessage Xml(XElement root) =>
        new(HttpStatusCode.OK)
        {
            Content = new StringContent(new XDocument(root).ToString(), Encoding.UTF8, "application/xml"),
        };

    private static string Quote(string value) => $"\"{value}\"";

    private static string Unquote(string? value) => (value ?? string.Empty).Trim('"');

    private sealed record StoredObject(byte[]? Data, long Length, string ETag, DateTimeOffset LastModified);

    private sealed record Part(byte[]? Data, long Length, string ETag, string Crc32);

    private sealed class Upload(string key, string? checksumAlgorithm)
    {
        public string Key { get; } = key;

        public string? ChecksumAlgorithm { get; } = checksumAlgorithm;

        public SortedDictionary<int, Part> Parts { get; } = [];
    }

    // CRC-32 (IEEE), the algorithm S3 calls CRC32, so the fake can check the checksums the SDK sends.
    private sealed class Crc32
    {
        private static readonly uint[] Table = BuildTable();
        private uint _value = 0xFFFFFFFF;

        public void Append(ReadOnlySpan<byte> bytes)
        {
            foreach (var b in bytes)
            {
                _value = Table[(_value ^ b) & 0xFF] ^ (_value >> 8);
            }
        }

        public string ToBase64()
        {
            var final = ~_value;
            return Convert.ToBase64String([(byte)(final >> 24), (byte)(final >> 16), (byte)(final >> 8), (byte)final]);
        }

        private static uint[] BuildTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var crc = i;
                for (var bit = 0; bit < 8; bit++)
                {
                    crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320 : crc >> 1;
                }

                table[i] = crc;
            }

            return table;
        }
    }

    private sealed class FakeHttpClientFactory(FakeS3 fake) : HttpClientFactory
    {
        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => new(new FakeHandler(fake), disposeHandler: true);

        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;

        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => true;

        public override string GetConfigUniqueString(IClientConfig clientConfig) => "fake-s3";
    }

    private sealed class FakeHandler(FakeS3 fake) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            fake.HandleAsync(request, cancellationToken);
    }
}
