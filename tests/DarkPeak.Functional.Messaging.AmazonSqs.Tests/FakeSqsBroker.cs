using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;

namespace DarkPeak.Functional.Messaging.AmazonSqs.Tests;

/// <summary>One request the fake received, in the order it arrived.</summary>
/// <param name="Index">The position in the call log.</param>
/// <param name="Method">The SDK method without <c>Async</c>, such as <c>SendMessage</c>.</param>
/// <param name="Request">The request object the transport sent.</param>
public sealed record SqsCall(int Index, string Method, object Request);

/// <summary>A message on a fake queue, as a test sees it.</summary>
public sealed record FakeMessageView(
    string Id,
    string Body,
    IReadOnlyDictionary<string, MessageAttributeValue> Attributes,
    string? GroupId,
    int ReceiveCount,
    bool Visible,
    bool InFlight,
    DateTimeOffset VisibleAt,
    string? SourceArn,
    string? Receipt);

/// <summary>Blocks the calls it matches until it is released, so that a test can look at what happens while a call is in flight.</summary>
public sealed class SqsGate
{
    private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _entered;

    internal SqsGate(string method, Func<object, bool>? when, bool honourCancellation)
    {
        Method = method;
        When = when;
        HonourCancellation = honourCancellation;
    }

    internal string Method { get; }

    internal Func<object, bool>? When { get; }

    internal bool HonourCancellation { get; }

    /// <summary>Gets how many calls have reached the gate.</summary>
    public int Entered => Volatile.Read(ref _entered);

    internal Task Opened => _open.Task;

    internal void Enter() => Interlocked.Increment(ref _entered);

    /// <summary>Lets the blocked calls, and every later one, through.</summary>
    public void Release() => _open.TrySetResult();
}

/// <summary>
/// An in-memory Amazon SQS that implements the part of the service the transport uses, with the rules that matter to it: standard and FIFO
/// queues with message groups that lock while a message is in flight, visibility timeouts and receipt handles, redrive policies, batch calls with
/// per-entry results, queue attributes and tags, the validation of names and message attributes, and long polling on the <see cref="TimeProvider"/>.
/// It is exposed as an <see cref="IAmazonSQS"/> that throws for every method it does not implement.
/// </summary>
public sealed class FakeSqsBroker
{
    private const string Account = "000000000000";
    private const string Region = "us-east-1";
    private static readonly TimeSpan DedupWindow = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan MaxVisibility = TimeSpan.FromHours(12);
    private static readonly Regex QueueNamePattern = new("^[A-Za-z0-9_-]{1,80}(\\.fifo)?$", RegexOptions.Compiled);
    private static readonly Regex AttributeNamePattern = new("^[A-Za-z0-9_.-]{1,256}$", RegexOptions.Compiled);

    private readonly Lock _gate = new();
    private readonly TimeProvider _time;
    private readonly Dictionary<string, Queue> _queues = new(StringComparer.Ordinal);
    private readonly List<SqsCall> _calls = [];
    private readonly List<Fault> _faults = [];
    private readonly List<SqsGate> _gates = [];
    private TaskCompletionSource _changed = NewSignal();
    private long _sequence;
    private int _handles;
    private bool _clientDisposed;

    /// <summary>Initializes a new instance of the <see cref="FakeSqsBroker"/> class.</summary>
    /// <param name="time">The clock the broker's visibility, delays and long polls run on; the system clock by default.</param>
    public FakeSqsBroker(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        var proxy = DispatchProxy.Create<IAmazonSQS, FakeSqsProxy>();
        ((FakeSqsProxy)(object)proxy).Broker = this;
        Client = proxy;
    }

    /// <summary>Gets the client to hand to the transport.</summary>
    public IAmazonSQS Client { get; }

    /// <summary>Gets a value indicating whether the client was disposed.</summary>
    public bool ClientDisposed => Volatile.Read(ref _clientDisposed);

    /// <summary>
    /// Gets or sets whether a standard queue answers success to a delete that carries the receipt handle of an earlier receive and keeps the
    /// message, as the service does. A FIFO queue refuses such a handle whatever this says, and so does the fake by default.
    /// </summary>
    public bool AcceptStaleReceipts { get; set; }

    /// <summary>
    /// Gets or sets a hook that can change each message a receive returns before the caller sees it, as a misbehaving broker or proxy would.
    /// </summary>
    public Action<Message>? OnReceived { get; set; }

    /// <summary>
    /// Gets or sets a hook that can change the answer of each <c>SendMessageBatch</c> after the broker accepted its entries, for example to leave an
    /// entry out of it, as a response that was cut short or lost would: the message is in the queue and the caller was not told.
    /// </summary>
    public Action<SendMessageBatchRequest, SendMessageBatchResponse>? OnBatchSent { get; set; }

    /// <summary>Gets a snapshot of every call received so far.</summary>
    public IReadOnlyList<SqsCall> Calls
    {
        get
        {
            lock (_gate)
                return [.. _calls];
        }
    }

    /// <summary>Gets the names of the queues that exist.</summary>
    public IReadOnlyList<string> QueueNames
    {
        get
        {
            lock (_gate)
                return [.. _queues.Keys.Order(StringComparer.Ordinal)];
        }
    }

    /// <summary>Gets the requests of one SDK method, in the order they arrived.</summary>
    /// <typeparam name="TRequest">The request type.</typeparam>
    /// <param name="method">The method name without <c>Async</c>.</param>
    /// <returns>The requests.</returns>
    public IReadOnlyList<TRequest> Requests<TRequest>(string method)
        where TRequest : class
    {
        lock (_gate)
            return [.. _calls.Where(call => call.Method == method).Select(call => (TRequest)call.Request)];
    }

    /// <summary>Counts the calls of one SDK method.</summary>
    /// <param name="method">The method name without <c>Async</c>.</param>
    /// <returns>The number of calls.</returns>
    public int Count(string method)
    {
        lock (_gate)
            return _calls.Count(call => call.Method == method);
    }

    /// <summary>Says whether a queue exists.</summary>
    /// <param name="name">The queue name.</param>
    /// <returns><c>true</c> when it exists.</returns>
    public bool Exists(string name)
    {
        lock (_gate)
            return _queues.ContainsKey(name);
    }

    /// <summary>Gets the URL of a queue that exists.</summary>
    /// <param name="name">The queue name.</param>
    /// <returns>The URL.</returns>
    public string Url(string name)
    {
        lock (_gate)
            return Required(name).Url;
    }

    /// <summary>Gets the ARN of a queue that exists.</summary>
    /// <param name="name">The queue name.</param>
    /// <returns>The ARN.</returns>
    public string Arn(string name)
    {
        lock (_gate)
            return Required(name).Arn;
    }

    /// <summary>Gets the attributes a queue was created with.</summary>
    /// <param name="name">The queue name.</param>
    /// <returns>The attributes.</returns>
    public IReadOnlyDictionary<string, string> Attributes(string name)
    {
        lock (_gate)
            return new Dictionary<string, string>(Required(name).Attributes);
    }

    /// <summary>Gets the tags of a queue.</summary>
    /// <param name="name">The queue name.</param>
    /// <returns>The tags.</returns>
    public IReadOnlyDictionary<string, string> Tags(string name)
    {
        lock (_gate)
            return new Dictionary<string, string>(Required(name).Tags);
    }

    /// <summary>Sets a tag on a queue directly, as another process would.</summary>
    /// <param name="name">The queue name.</param>
    /// <param name="key">The tag key.</param>
    /// <param name="value">The tag value.</param>
    public void SetTag(string name, string key, string value)
    {
        lock (_gate)
            Required(name).Tags[key] = value;
    }

    /// <summary>Gets the messages on a queue, in the order they were sent.</summary>
    /// <param name="name">The queue name.</param>
    /// <returns>The messages.</returns>
    public IReadOnlyList<FakeMessageView> Messages(string name)
    {
        lock (_gate)
        {
            var now = _time.GetUtcNow();
            return
            [
                .. Required(name).Messages.Select(message => new FakeMessageView(
                    message.Id,
                    message.Body,
                    message.Attributes,
                    message.GroupId,
                    message.ReceiveCount,
                    message.VisibleAt <= now,
                    message.InFlight(now),
                    message.VisibleAt,
                    message.SourceArn,
                    message.Receipt)),
            ];
        }
    }

    /// <summary>Creates a queue directly, as infrastructure code would, and returns its URL.</summary>
    /// <param name="name">The queue name.</param>
    /// <param name="attributes">The attributes, such as a <c>RedrivePolicy</c>.</param>
    /// <returns>The queue URL.</returns>
    public string CreateQueue(string name, IReadOnlyDictionary<string, string>? attributes = null)
    {
        lock (_gate)
            return Create(name, attributes ?? new Dictionary<string, string>(), null).Url;
    }

    /// <summary>Puts a message on a queue directly, as another producer (with no darkpeak headers) would.</summary>
    /// <param name="queue">The queue name.</param>
    /// <param name="body">The body.</param>
    /// <param name="attributes">The message attributes.</param>
    /// <param name="groupId">The message group of a FIFO queue.</param>
    /// <returns>The message id.</returns>
    public string Inject(
        string queue, string body, IReadOnlyDictionary<string, MessageAttributeValue>? attributes = null, string? groupId = null)
    {
        lock (_gate)
        {
            var target = Required(queue);
            var message = Accept(target, body, attributes, null, groupId ?? (target.Fifo ? "g" : null), target.Fifo ? Guid.NewGuid().ToString("N") : null);
            Notify();
            return message.Id;
        }
    }

    /// <summary>Makes the next calls of a method fail.</summary>
    /// <param name="method">The method name without <c>Async</c>.</param>
    /// <param name="exception">Creates the exception to throw.</param>
    /// <param name="times">How many calls fail; all of them by default.</param>
    /// <param name="when">Limits the failure to the requests it accepts.</param>
    public void Fail(string method, Func<Exception> exception, int times = int.MaxValue, Func<object, bool>? when = null)
    {
        lock (_gate)
            _faults.Add(new Fault(method, when, exception, times));
    }

    /// <summary>Stops failing the calls of a method.</summary>
    /// <param name="method">The method name without <c>Async</c>.</param>
    public void Heal(string method)
    {
        lock (_gate)
            _faults.RemoveAll(fault => fault.Method == method);
    }

    /// <summary>Holds the calls of a method until the returned gate is released.</summary>
    /// <param name="method">The method name without <c>Async</c>.</param>
    /// <param name="when">Limits the gate to the requests it accepts.</param>
    /// <param name="honourCancellation">Whether a held call ends when its token is cancelled; one that does not behaves like a call stuck in the network.</param>
    /// <returns>The gate.</returns>
    public SqsGate Hold(string method, Func<object, bool>? when = null, bool honourCancellation = true)
    {
        var gate = new SqsGate(method, when, honourCancellation);
        lock (_gate)
            _gates.Add(gate);

        return gate;
    }

    internal void MarkClientDisposed() => Volatile.Write(ref _clientDisposed, true);

    public async Task<CreateQueueResponse> CreateQueueAsync(CreateQueueRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("CreateQueue", request, cancellationToken);
        lock (_gate)
        {
            var queue = Create(request.QueueName, request.Attributes ?? [], request.Tags);
            return new CreateQueueResponse { QueueUrl = queue.Url };
        }
    }

    public async Task<GetQueueUrlResponse> GetQueueUrlAsync(GetQueueUrlRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("GetQueueUrl", request, cancellationToken);
        lock (_gate)
        {
            return _queues.TryGetValue(request.QueueName, out var queue)
                ? new GetQueueUrlResponse { QueueUrl = queue.Url }
                : throw new QueueDoesNotExistException("The specified queue does not exist.");
        }
    }

    public async Task<GetQueueAttributesResponse> GetQueueAttributesAsync(GetQueueAttributesRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("GetQueueAttributes", request, cancellationToken);
        lock (_gate)
        {
            var all = Describe(Find(request.QueueUrl));
            var wanted = request.AttributeNames ?? [];
            return new GetQueueAttributesResponse
            {
                Attributes = wanted.Contains("All")
                    ? all
                    : all.Where(pair => wanted.Contains(pair.Key)).ToDictionary(static pair => pair.Key, static pair => pair.Value),
            };
        }
    }

    public async Task<ListQueuesResponse> ListQueuesAsync(ListQueuesRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("ListQueues", request, cancellationToken);
        lock (_gate)
        {
            var matching = _queues.Values
                .Where(queue => request.QueueNamePrefix is not { Length: > 0 } prefix || queue.Name.StartsWith(prefix, StringComparison.Ordinal))
                .OrderBy(static queue => queue.Name, StringComparer.Ordinal)
                .ToList();

            var start = int.TryParse(request.NextToken, NumberStyles.None, CultureInfo.InvariantCulture, out var offset) ? offset : 0;
            var size = request.MaxResults ?? 1000;
            var page = matching.Skip(start).Take(size).ToList();
            return new ListQueuesResponse
            {
                QueueUrls = [.. page.Select(static queue => queue.Url)],
                NextToken = start + page.Count < matching.Count ? (start + page.Count).ToString(CultureInfo.InvariantCulture) : null,
            };
        }
    }

    public async Task<ListQueueTagsResponse> ListQueueTagsAsync(ListQueueTagsRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("ListQueueTags", request, cancellationToken);
        lock (_gate)
            return new ListQueueTagsResponse { Tags = new Dictionary<string, string>(Find(request.QueueUrl).Tags) };
    }

    public async Task<TagQueueResponse> TagQueueAsync(TagQueueRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("TagQueue", request, cancellationToken);
        lock (_gate)
        {
            var queue = Find(request.QueueUrl);
            foreach (var (key, value) in request.Tags ?? [])
                queue.Tags[key] = value;

            return new TagQueueResponse();
        }
    }

    public async Task<DeleteQueueResponse> DeleteQueueAsync(DeleteQueueRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("DeleteQueue", request, cancellationToken);
        lock (_gate)
        {
            _queues.Remove(Find(request.QueueUrl).Name);
            Notify();
            return new DeleteQueueResponse();
        }
    }

    public async Task<SendMessageResponse> SendMessageAsync(SendMessageRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("SendMessage", request, cancellationToken);
        lock (_gate)
        {
            var queue = Find(request.QueueUrl);
            var message = Accept(
                queue, request.MessageBody, request.MessageAttributes, request.DelaySeconds, request.MessageGroupId, request.MessageDeduplicationId);

            Notify();
            return new SendMessageResponse { MessageId = message.Id };
        }
    }

    public async Task<SendMessageBatchResponse> SendMessageBatchAsync(SendMessageBatchRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("SendMessageBatch", request, cancellationToken);
        lock (_gate)
        {
            var queue = Find(request.QueueUrl);
            var entries = request.Entries ?? [];
            ValidateBatch(entries.Select(static entry => entry.Id), entries.Sum(static entry => Size(entry.MessageBody, entry.MessageAttributes)));
            var response = new SendMessageBatchResponse { Successful = [], Failed = [] };
            foreach (var entry in entries)
            {
                try
                {
                    var message = Accept(
                        queue, entry.MessageBody, entry.MessageAttributes, entry.DelaySeconds, entry.MessageGroupId, entry.MessageDeduplicationId);

                    response.Successful.Add(new SendMessageBatchResultEntry { Id = entry.Id, MessageId = message.Id });
                }
                catch (AmazonSQSException exception)
                {
                    response.Failed.Add(new BatchResultErrorEntry
                    {
                        Id = entry.Id,
                        Code = exception.ErrorCode,
                        Message = exception.Message,
                        SenderFault = true,
                    });
                }
            }

            Notify();
            OnBatchSent?.Invoke(request, response);
            return response;
        }
    }

    public async Task<ReceiveMessageResponse> ReceiveMessageAsync(ReceiveMessageRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("ReceiveMessage", request, cancellationToken);
        var max = request.MaxNumberOfMessages ?? 1;
        if (max is < 1 or > 10)
            throw Invalid("MaxNumberOfMessages must be between 1 and 10.");

        var wait = request.WaitTimeSeconds ?? 0;
        if (wait is < 0 or > 20)
            throw Invalid("WaitTimeSeconds must be between 0 and 20.");

        var deadline = _time.GetUtcNow().AddSeconds(wait);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Task changed;
            lock (_gate)
            {
                var queue = Find(request.QueueUrl);
                var now = _time.GetUtcNow();
                var taken = Take(queue, request, max, now);
                if (taken.Count > 0)
                    return new ReceiveMessageResponse { Messages = taken };

                if (now >= deadline)
                    return new ReceiveMessageResponse { Messages = [] };

                changed = _changed.Task;
            }

            // Something that arrives wakes the poll at once; what only becomes visible with time is noticed on the next tick.
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var tick = Task.Delay(TimeSpan.FromMilliseconds(20), _time, wake.Token);
            await Task.WhenAny(changed, tick);
            await wake.CancelAsync();
        }
    }

    public async Task<DeleteMessageResponse> DeleteMessageAsync(DeleteMessageRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("DeleteMessage", request, cancellationToken);
        lock (_gate)
        {
            Delete(Find(request.QueueUrl), request.ReceiptHandle);
            Notify();
            return new DeleteMessageResponse();
        }
    }

    public async Task<DeleteMessageBatchResponse> DeleteMessageBatchAsync(DeleteMessageBatchRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("DeleteMessageBatch", request, cancellationToken);
        lock (_gate)
        {
            var queue = Find(request.QueueUrl);
            var entries = request.Entries ?? [];
            ValidateBatch(entries.Select(static entry => entry.Id), 0);
            var response = new DeleteMessageBatchResponse { Successful = [], Failed = [] };
            foreach (var entry in entries)
            {
                try
                {
                    Delete(queue, entry.ReceiptHandle);
                    response.Successful.Add(new DeleteMessageBatchResultEntry { Id = entry.Id });
                }
                catch (AmazonSQSException exception)
                {
                    response.Failed.Add(Failure(entry.Id, exception));
                }
            }

            Notify();
            return response;
        }
    }

    public async Task<ChangeMessageVisibilityResponse> ChangeMessageVisibilityAsync(
        ChangeMessageVisibilityRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("ChangeMessageVisibility", request, cancellationToken);
        lock (_gate)
        {
            ChangeVisibility(Find(request.QueueUrl), request.ReceiptHandle, request.VisibilityTimeout ?? 0);
            Notify();
            return new ChangeMessageVisibilityResponse();
        }
    }

    public async Task<ChangeMessageVisibilityBatchResponse> ChangeMessageVisibilityBatchAsync(
        ChangeMessageVisibilityBatchRequest request, CancellationToken cancellationToken)
    {
        await EnterAsync("ChangeMessageVisibilityBatch", request, cancellationToken);
        lock (_gate)
        {
            var queue = Find(request.QueueUrl);
            var entries = request.Entries ?? [];
            ValidateBatch(entries.Select(static entry => entry.Id), 0);
            var response = new ChangeMessageVisibilityBatchResponse { Successful = [], Failed = [] };
            foreach (var entry in entries)
            {
                try
                {
                    ChangeVisibility(queue, entry.ReceiptHandle, entry.VisibilityTimeout ?? 0);
                    response.Successful.Add(new ChangeMessageVisibilityBatchResultEntry { Id = entry.Id });
                }
                catch (AmazonSQSException exception)
                {
                    response.Failed.Add(Failure(entry.Id, exception));
                }
            }

            Notify();
            return response;
        }
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static AmazonSQSException Invalid(string message) =>
        new(message, ErrorType.Sender, "InvalidParameterValue", "fake-request", HttpStatusCode.BadRequest);

    private static BatchResultErrorEntry Failure(string id, AmazonSQSException exception) => new()
    {
        Id = id,
        Code = exception.ErrorCode ?? exception.GetType().Name.Replace("Exception", string.Empty, StringComparison.Ordinal),
        Message = exception.Message,
        SenderFault = true,
    };

    private static int Size(string? body, Dictionary<string, MessageAttributeValue>? attributes) =>
        System.Text.Encoding.UTF8.GetByteCount(body ?? string.Empty)
        + (attributes ?? []).Sum(static pair => System.Text.Encoding.UTF8.GetByteCount(pair.Key)
            + System.Text.Encoding.UTF8.GetByteCount(pair.Value.DataType ?? string.Empty)
            + System.Text.Encoding.UTF8.GetByteCount(pair.Value.StringValue ?? string.Empty)
            + (int)(pair.Value.BinaryValue?.Length ?? 0));

    private static void ValidateBatch(IEnumerable<string> ids, int totalBytes)
    {
        var list = ids.ToList();
        if (list.Count == 0)
            throw new EmptyBatchRequestException("There should be at least one entry in the batch.");

        if (list.Count > 10)
            throw new TooManyEntriesInBatchRequestException("Maximum number of entries per request are 10.");

        if (list.Distinct(StringComparer.Ordinal).Count() != list.Count)
            throw new BatchEntryIdsNotDistinctException("Two or more batch entries have the same Id.");

        if (totalBytes > 1_048_576)
            throw new BatchRequestTooLongException("The length of all the messages put together is more than the limit.");
    }

    private Task EnterAsync(string method, object request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        SqsGate[] gates;
        Exception? fault = null;
        lock (_gate)
        {
            _calls.Add(new SqsCall(_calls.Count, method, request));
            gates = [.. _gates.Where(gate => gate.Method == method && (gate.When is null || gate.When(request)))];
            foreach (var candidate in _faults)
            {
                if (candidate.Method != method || candidate.Remaining <= 0 || (candidate.When is not null && !candidate.When(request)))
                    continue;

                candidate.Remaining--;
                fault = candidate.Create();
                break;
            }
        }

        return gates.Length == 0 ? Throw(fault) : WaitAsync(gates, fault, cancellationToken);

        static Task Throw(Exception? fault) => fault is null ? Task.CompletedTask : Task.FromException(fault);

        static async Task WaitAsync(SqsGate[] gates, Exception? fault, CancellationToken cancellationToken)
        {
            foreach (var gate in gates)
            {
                gate.Enter();
                await (gate.HonourCancellation ? gate.Opened.WaitAsync(cancellationToken) : gate.Opened);
            }

            if (fault is not null)
                throw fault;
        }
    }

    private void Notify()
    {
        var previous = _changed;
        _changed = NewSignal();
        previous.TrySetResult();
    }

    private Queue Required(string name) =>
        _queues.TryGetValue(name, out var queue) ? queue : throw new InvalidOperationException($"The fake has no queue {name}.");

    private Queue Find(string? url)
    {
        var name = url is null ? string.Empty : url[(url.LastIndexOf('/') + 1)..];
        return _queues.TryGetValue(name, out var queue) && queue.Url == url
            ? queue
            : throw new QueueDoesNotExistException("The specified queue does not exist.");
    }

    private Queue FindByArn(string arn) =>
        _queues.Values.FirstOrDefault(queue => queue.Arn == arn)
        ?? throw Invalid("Dead letter target does not exist.");

    private Queue Create(string? name, IReadOnlyDictionary<string, string> attributes, Dictionary<string, string>? tags)
    {
        if (name is null || !QueueNamePattern.IsMatch(name))
            throw Invalid("Can only include alphanumeric characters, hyphens, or underscores. 1 to 80 in length.");

        var fifo = name.EndsWith(".fifo", StringComparison.Ordinal);
        var declaredFifo = attributes.TryGetValue("FifoQueue", out var flag) && flag == "true";
        if (fifo != declaredFifo)
            throw Invalid("The name of a FIFO queue can only include alphanumeric characters, hyphens, or underscores, must end with .fifo suffix.");

        var normalized = new Dictionary<string, string>(attributes, StringComparer.Ordinal);
        if (_queues.TryGetValue(name, out var existing))
        {
            foreach (var (key, value) in normalized)
            {
                if (!existing.Attributes.TryGetValue(key, out var current) || current != value)
                    throw new QueueNameExistsException($"A queue already exists with the same name and a different value for attribute {key}");
            }

            return existing;
        }

        if (normalized.TryGetValue("RedrivePolicy", out var policy))
        {
            var (arn, _) = ParseRedrive(policy);
            var target = FindByArn(arn);
            if (fifo && !target.Fifo)
                throw Invalid("The dead-letter queue of a FIFO queue must also be a FIFO queue.");
        }

        foreach (var (key, fallback) in new Dictionary<string, string>
        {
            ["VisibilityTimeout"] = "30",
            ["MessageRetentionPeriod"] = "345600",
            ["DelaySeconds"] = "0",
            ["MaximumMessageSize"] = "1048576",
        })
        {
            normalized.TryAdd(key, fallback);
        }

        var queue = new Queue(name, $"http://sqs.fake.local/{Account}/{name}", $"arn:aws:sqs:{Region}:{Account}:{name}", fifo, normalized)
        {
            CreatedAt = _time.GetUtcNow(),
        };

        foreach (var (key, value) in tags ?? [])
            queue.Tags[key] = value;

        _queues[name] = queue;
        return queue;
    }

    private static (string Arn, int MaxReceiveCount) ParseRedrive(string policy)
    {
        try
        {
            using var document = JsonDocument.Parse(policy);
            var root = document.RootElement;
            var count = root.GetProperty("maxReceiveCount");
            return (
                root.GetProperty("deadLetterTargetArn").GetString()!,
                count.ValueKind == JsonValueKind.Number ? count.GetInt32() : int.Parse(count.GetString()!, CultureInfo.InvariantCulture));
        }
        catch (Exception exception) when (exception is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw Invalid("RedrivePolicy is invalid.");
        }
    }

    private Dictionary<string, string> Describe(Queue queue)
    {
        var now = _time.GetUtcNow();
        var result = new Dictionary<string, string>(queue.Attributes, StringComparer.Ordinal)
        {
            ["QueueArn"] = queue.Arn,
            ["ApproximateNumberOfMessages"] = queue.Messages.Count(message => message.VisibleAt <= now).ToString(CultureInfo.InvariantCulture),
            ["ApproximateNumberOfMessagesNotVisible"] = queue.Messages.Count(message => message.InFlight(now)).ToString(CultureInfo.InvariantCulture),
            ["CreatedTimestamp"] = queue.CreatedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture),
        };

        return result;
    }

    private FakeMessage Accept(
        Queue queue,
        string? body,
        IReadOnlyDictionary<string, MessageAttributeValue>? attributes,
        int? delaySeconds,
        string? groupId,
        string? deduplicationId)
    {
        ValidateBody(body);
        ValidateAttributes(attributes);
        if (delaySeconds is < 0 or > 900)
            throw Invalid("DelaySeconds must be between 0 and 900.");

        var size = Size(body, attributes is null ? null : new Dictionary<string, MessageAttributeValue>(attributes));
        if (size > int.Parse(queue.Attributes["MaximumMessageSize"], CultureInfo.InvariantCulture))
            throw Invalid("One or more parameters are invalid. Reason: Message must be shorter than the maximum message size.");

        var now = _time.GetUtcNow();
        if (queue.Fifo)
        {
            if (string.IsNullOrEmpty(groupId))
                throw new AmazonSQSException("The request must contain the parameter MessageGroupId.", ErrorType.Sender, "MissingParameter", "fake-request", HttpStatusCode.BadRequest);

            if (string.IsNullOrEmpty(deduplicationId))
                throw Invalid("The queue should either have ContentBasedDeduplication enabled or MessageDeduplicationId provided explicitly.");

            if (delaySeconds is > 0)
                throw Invalid("The request include parameter that is not valid for this queue type: DelaySeconds.");

            if (queue.Dedup.TryGetValue(deduplicationId, out var seen) && seen.Expires > now)
                return seen.Message;
        }
        else if (groupId is not null || deduplicationId is not null)
        {
            throw Invalid("The request include parameter that is not valid for this queue type.");
        }

        var message = new FakeMessage
        {
            Id = Guid.NewGuid().ToString(),
            Body = body!,
            Attributes = attributes is null ? [] : new Dictionary<string, MessageAttributeValue>(attributes),
            GroupId = queue.Fifo ? groupId : null,
            DeduplicationId = queue.Fifo ? deduplicationId : null,
            Sequence = ++_sequence,
            SentAt = now,
            VisibleAt = now.AddSeconds(delaySeconds ?? 0),
        };

        queue.Messages.Add(message);
        if (queue.Fifo)
            queue.Dedup[deduplicationId!] = new Seen(message, now + DedupWindow);

        return message;
    }

    private static void ValidateBody(string? body)
    {
        if (string.IsNullOrEmpty(body))
            throw Invalid("The request must contain the parameter MessageBody.");

        foreach (var rune in body.EnumerateRunes())
        {
            var value = rune.Value;
            var allowed = value is 0x9 or 0xA or 0xD || value is >= 0x20 and <= 0xD7FF || value is >= 0xE000 and <= 0xFFFD || value >= 0x10000;
            if (!allowed)
                throw new InvalidMessageContentsException("Invalid characters found. Valid unicode characters are #x9 | #xA | #xD | #x20 to #xD7FF | #xE000 to #xFFFD | #x10000 to #x10FFFF");
        }
    }

    private static void ValidateAttributes(IReadOnlyDictionary<string, MessageAttributeValue>? attributes)
    {
        if (attributes is null)
            return;

        if (attributes.Count > 10)
            throw Invalid("Number of message attributes [" + attributes.Count + "] exceeds the allowed maximum [10].");

        foreach (var (name, value) in attributes)
        {
            if (!AttributeNamePattern.IsMatch(name)
                || name.StartsWith("AWS.", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith("Amazon.", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith('.')
                || name.EndsWith('.')
                || name.Contains("..", StringComparison.Ordinal))
                throw Invalid($"Invalid message attribute name {name}.");

            var type = value.DataType ?? string.Empty;
            var isString = type == "String" || type.StartsWith("String.", StringComparison.Ordinal);
            var isNumber = type == "Number" || type.StartsWith("Number.", StringComparison.Ordinal);
            var isBinary = type == "Binary" || type.StartsWith("Binary.", StringComparison.Ordinal);
            if (!isString && !isNumber && !isBinary)
                throw Invalid($"The message attribute '{name}' has an invalid message attribute type.");

            if ((isString || isNumber) && string.IsNullOrEmpty(value.StringValue))
                throw Invalid($"Message attribute '{name}' must contain a non-empty value of type '{type}'.");

            if (isBinary && (value.BinaryValue is null || value.BinaryValue.Length == 0))
                throw Invalid($"Message attribute '{name}' must contain a non-empty value of type '{type}'.");
        }
    }

    private void RedriveExhausted(Queue queue, DateTimeOffset now)
    {
        if (!queue.Attributes.TryGetValue("RedrivePolicy", out var policy))
            return;

        var (arn, limit) = ParseRedrive(policy);
        var target = _queues.Values.FirstOrDefault(candidate => candidate.Arn == arn);
        if (target is null)
            return;

        foreach (var message in queue.Messages.Where(message => message.VisibleAt <= now && message.ReceiveCount >= limit).ToList())
        {
            queue.Messages.Remove(message);
            message.SourceArn = queue.Arn;
            message.Receipt = null;
            message.ReceiveCount = 0;
            message.Sequence = ++_sequence;
            message.VisibleAt = now;
            target.Messages.Add(message);
        }
    }

    private List<Message> Take(Queue queue, ReceiveMessageRequest request, int max, DateTimeOffset now)
    {
        var visibility = request.VisibilityTimeout ?? int.Parse(queue.Attributes["VisibilityTimeout"], CultureInfo.InvariantCulture);
        if (visibility is < 0 or > 43200)
            throw Invalid("VisibilityTimeout must be between 0 and 43200.");

        RedriveExhausted(queue, now);
        var chosen = new List<FakeMessage>();
        if (!queue.Fifo)
        {
            foreach (var message in queue.Messages.Where(message => message.VisibleAt <= now))
            {
                chosen.Add(message);
                if (chosen.Count == max)
                    break;
            }
        }
        else
        {
            // A message group is locked while any of its messages is in flight; the messages that are visible after it wait for it.
            var locked = queue.Messages.Where(message => message.InFlight(now)).Select(static message => message.GroupId!).ToHashSet(StringComparer.Ordinal);
            foreach (var group in queue.Messages.GroupBy(static message => message.GroupId!, StringComparer.Ordinal))
            {
                if (locked.Contains(group.Key))
                    continue;

                foreach (var message in group)
                {
                    if (message.VisibleAt > now)
                        break;

                    chosen.Add(message);
                    if (chosen.Count == max)
                        break;
                }

                if (chosen.Count == max)
                    break;
            }
        }

        var system = request.MessageSystemAttributeNames ?? [];
        var names = request.MessageAttributeNames ?? [];
        var received = new List<Message>(chosen.Count);
        foreach (var message in chosen)
        {
            message.ReceiveCount++;
            message.FirstReceivedAt ??= now;
            message.ReceivedAt = now;
            message.Receipt = $"receipt-{Interlocked.Increment(ref _handles)}-{message.Id}";
            message.Handles.Add(message.Receipt);
            message.VisibleAt = now.AddSeconds(visibility);
            var delivered = new Message
            {
                MessageId = message.Id,
                ReceiptHandle = message.Receipt,
                Body = message.Body,
                Attributes = SystemAttributes(message, system),
                MessageAttributes = names.Count == 0
                    ? []
                    : message.Attributes
                        .Where(pair => names.Contains("All") || names.Contains(".*") || names.Contains(pair.Key))
                        .ToDictionary(static pair => pair.Key, static pair => Clone(pair.Value)),
            };

            OnReceived?.Invoke(delivered);
            received.Add(delivered);
        }

        return received;
    }

    private static Dictionary<string, string> SystemAttributes(FakeMessage message, List<string> requested)
    {
        var all = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ApproximateReceiveCount"] = message.ReceiveCount.ToString(CultureInfo.InvariantCulture),
            ["SentTimestamp"] = message.SentAt.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["ApproximateFirstReceiveTimestamp"] = message.FirstReceivedAt!.Value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
            ["SenderId"] = Account,
        };

        if (message.GroupId is not null)
        {
            all["MessageGroupId"] = message.GroupId;
            all["MessageDeduplicationId"] = message.DeduplicationId!;
            all["SequenceNumber"] = message.Sequence.ToString(CultureInfo.InvariantCulture);
        }

        if (message.SourceArn is not null)
            all["DeadLetterQueueSourceArn"] = message.SourceArn;

        return requested.Contains("All")
            ? all
            : all.Where(pair => requested.Contains(pair.Key)).ToDictionary(static pair => pair.Key, static pair => pair.Value);
    }

    private static MessageAttributeValue Clone(MessageAttributeValue value) => new()
    {
        DataType = value.DataType,
        StringValue = value.StringValue,
        BinaryValue = value.BinaryValue is { } binary ? new MemoryStream(binary.ToArray()) : null,
    };

    private void Delete(Queue queue, string? handle)
    {
        if (string.IsNullOrEmpty(handle))
            throw new ReceiptHandleIsInvalidException("The input receipt handle is invalid.");

        foreach (var message in queue.Messages)
        {
            if (!message.Handles.Contains(handle))
                continue;

            if (message.Receipt != handle)
            {
                if (AcceptStaleReceipts && !queue.Fifo)
                    return;

                throw new ReceiptHandleIsInvalidException("The input receipt handle is not a valid receipt handle: it is not the latest of the message.");
            }

            queue.Messages.Remove(message);
            return;
        }
    }

    private void ChangeVisibility(Queue queue, string? handle, int seconds)
    {
        if (string.IsNullOrEmpty(handle))
            throw new ReceiptHandleIsInvalidException("The input receipt handle is invalid.");

        if (seconds is < 0 or > 43200)
            throw Invalid("VisibilityTimeout must be between 0 and 43200.");

        var now = _time.GetUtcNow();
        var message = queue.Messages.FirstOrDefault(candidate => candidate.Handles.Contains(handle))
            ?? throw new MessageNotInflightException("Message does not exist or is not available for visibility timeout change.");

        if (message.Receipt != handle)
            throw new ReceiptHandleIsInvalidException("The input receipt handle is not a valid receipt handle: it is not the latest of the message.");

        if (!message.InFlight(now))
            throw new MessageNotInflightException("Message is not in flight.");

        if (now.AddSeconds(seconds) - message.ReceivedAt > MaxVisibility)
            throw Invalid("Total VisibilityTimeout for the message is beyond the limit [43200 seconds].");

        message.VisibleAt = now.AddSeconds(seconds);
    }

    private sealed class Fault(string method, Func<object, bool>? when, Func<Exception> create, int remaining)
    {
        public string Method { get; } = method;

        public Func<object, bool>? When { get; } = when;

        public Func<Exception> Create { get; } = create;

        public int Remaining { get; set; } = remaining;
    }

    private sealed record Seen(FakeMessage Message, DateTimeOffset Expires);

    private sealed class FakeMessage
    {
        public required string Id { get; init; }

        public required string Body { get; init; }

        public required Dictionary<string, MessageAttributeValue> Attributes { get; init; }

        public string? GroupId { get; init; }

        public string? DeduplicationId { get; init; }

        public long Sequence { get; set; }

        public DateTimeOffset SentAt { get; init; }

        public DateTimeOffset VisibleAt { get; set; }

        public DateTimeOffset? FirstReceivedAt { get; set; }

        public DateTimeOffset ReceivedAt { get; set; }

        public int ReceiveCount { get; set; }

        public string? Receipt { get; set; }

        public HashSet<string> Handles { get; } = new(StringComparer.Ordinal);

        public string? SourceArn { get; set; }

        public bool InFlight(DateTimeOffset now) => Receipt is not null && VisibleAt > now;
    }

    private sealed class Queue(string name, string url, string arn, bool fifo, Dictionary<string, string> attributes)
    {
        public string Name { get; } = name;

        public string Url { get; } = url;

        public string Arn { get; } = arn;

        public bool Fifo { get; } = fifo;

        public Dictionary<string, string> Attributes { get; } = attributes;

        public Dictionary<string, string> Tags { get; } = new(StringComparer.Ordinal);

        public List<FakeMessage> Messages { get; } = [];

        public Dictionary<string, Seen> Dedup { get; } = new(StringComparer.Ordinal);

        public DateTimeOffset CreatedAt { get; init; }
    }
}

/// <summary>Forwards every call on the SDK interface to the same-named method of the <see cref="FakeSqsBroker"/>.</summary>
public class FakeSqsProxy : DispatchProxy
{
    /// <summary>Gets or sets the broker that answers the calls.</summary>
    public FakeSqsBroker Broker { get; set; } = null!;

    /// <inheritdoc />
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        ArgumentNullException.ThrowIfNull(targetMethod);
        if (targetMethod.Name == nameof(IDisposable.Dispose))
        {
            Broker.MarkClientDisposed();
            return null;
        }

        var parameters = targetMethod.GetParameters().Select(static parameter => parameter.ParameterType).ToArray();
        var handler = typeof(FakeSqsBroker).GetMethod(targetMethod.Name, BindingFlags.Instance | BindingFlags.Public, null, parameters, null)
            ?? throw new NotSupportedException($"The fake SQS does not implement {targetMethod.Name}({string.Join(", ", parameters.Select(static type => type.Name))}).");

        try
        {
            return handler.Invoke(Broker, args);
        }
        catch (TargetInvocationException exception) when (exception.InnerException is not null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
    }
}
