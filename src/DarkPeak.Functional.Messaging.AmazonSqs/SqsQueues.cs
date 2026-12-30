using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using Amazon.SQS.Model;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging.AmazonSqs;

internal readonly record struct SqsQueue(string Name, string Url)
{
    public bool Fifo => Name.EndsWith(".fifo", StringComparison.Ordinal);
}

// Resolves queue names to URLs and owns the topology rules: a consumer creates its queue and the queue's dead-letter queue when they are
// missing (unless told not to), never touches a queue that exists, and a sender creates nothing.
internal sealed class SqsQueues(Amazon.SQS.IAmazonSQS sqs, SqsOptions options, TimeProvider time, ILogger logger)
{
    private const int CacheLimit = 1024;
    private const int MaxQueueNameLength = 80;
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromMinutes(5);

    private readonly ConcurrentDictionary<string, (SqsQueue Queue, DateTimeOffset Expires)> _cache = new(StringComparer.Ordinal);

    public static bool IsUrl(string value) =>
        value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    public static string NameOf(string destination)
    {
        if (!IsUrl(destination))
            return destination;

        var trimmed = destination.TrimEnd('/');
        return trimmed[(trimmed.LastIndexOf('/') + 1)..];
    }

    public string DeadLetterNameOf(string queueName)
    {
        var suffix = options.DeadLetterQueueSuffix;
        return queueName.EndsWith(".fifo", StringComparison.Ordinal) ? queueName[..^".fifo".Length] + suffix + ".fifo" : queueName + suffix;
    }

    // The conventional name of the dead-letter queue of a queue, or null when no queue can have that name because SQS limits names to 80 characters.
    private string? ConventionalDeadLetterName(string queueName)
    {
        var name = DeadLetterNameOf(queueName);
        return name.Length > MaxQueueNameLength ? null : name;
    }

    private static SqsFailureException DeadLetterNameTooLong(string queueName) => Failure(new MessagingConfigurationError
    {
        Message = $"The conventional dead-letter queue name for {queueName} would be longer than {MaxQueueNameLength} characters: "
            + "shorten the queue name, or give the queue a redrive policy that names its dead-letter queue.",
        Code = "QUEUE_NAME_TOO_LONG",
    });

    public async Task<SqsQueue?> TryResolveAsync(string destination, CancellationToken cancellationToken)
    {
        if (IsUrl(destination))
            return new SqsQueue(NameOf(destination), destination);

        var now = time.GetUtcNow();
        if (_cache.TryGetValue(destination, out var hit) && hit.Expires > now)
            return hit.Queue;

        try
        {
            var response = await sqs.GetQueueUrlAsync(new GetQueueUrlRequest { QueueName = destination }, cancellationToken);
            var queue = new SqsQueue(destination, response.QueueUrl);
            Remember(queue, now);
            return queue;
        }
        catch (Exception exception) when (SqsErrors.IsQueueMissing(exception))
        {
            _cache.TryRemove(destination, out _);
            return null;
        }
    }

    public void Forget(string destination) => _cache.TryRemove(destination, out _);

    public async Task<(SqsQueue Source, SqsQueue DeadLetters)> PrepareConsumerAsync(ConsumeEndpoint endpoint, CancellationToken cancellationToken)
    {
        var name = NameOf(endpoint.Queue);
        var fifo = name.EndsWith(".fifo", StringComparison.Ordinal);
        if (endpoint.Ordered && !fifo)
            throw Failure(new MessagingConfigurationError
            {
                Message = $"Queue {name} cannot be consumed in order: ordering by key needs a FIFO queue, whose name ends with .fifo.",
                Code = "ORDERING_NEEDS_FIFO",
            });

        if (endpoint.Ordered && endpoint.MaxInFlightPerKey > 10)
            throw Failure(new MessagingConfigurationError
            {
                Message = $"Queue {name} cannot keep {endpoint.MaxInFlightPerKey} messages of one key in flight: SQS hands out at most 10 messages of a message group per receive.",
                Code = "WINDOW_TOO_LARGE",
            });

        // Only the conventional name has to fit: a queue whose redrive policy names its dead-letter queue starts however long its own name is.
        var conventional = ConventionalDeadLetterName(name);
        var existing = await TryResolveAsync(endpoint.Queue, cancellationToken);
        if (existing is { } source)
        {
            SqsLog.QueueKept(logger, source.Name);
            var deadLetters = await TryResolveRedriveTargetAsync(source, cancellationToken)
                ?? (conventional is null ? null : await TryResolveAsync(conventional, cancellationToken));

            if (deadLetters is { } found)
                return (source, found);

            if (!options.CreateTopology)
                throw Failure(NoDeadLetterQueue(name));

            return (source, await CreateAsync(conventional ?? throw DeadLetterNameTooLong(name), DeadLetterAttributes(fifo), cancellationToken));
        }

        if (!options.CreateTopology || IsUrl(endpoint.Queue))
            throw Failure(new NotFoundError
            {
                Message = $"The SQS queue {name} does not exist and creating queues is turned off.",
                Code = SqsErrors.QueueNotFound,
                ResourceType = "queue",
                ResourceId = name,
            });

        // A queue is created together with its dead-letter queue, so a name that cannot be given one is refused before anything is created.
        var deadLetterName = conventional ?? throw DeadLetterNameTooLong(name);
        var deadLetterQueue = await TryResolveAsync(deadLetterName, cancellationToken)
            ?? await CreateAsync(deadLetterName, DeadLetterAttributes(fifo), cancellationToken);

        var arn = await ArnOfAsync(deadLetterQueue, cancellationToken);
        var created = await CreateAsync(name, SourceAttributes(fifo, arn, endpoint.MaxDeliveryAttempts), cancellationToken);
        return (created, deadLetterQueue);
    }

    // Where the dead letters of a queue are: the target of its redrive policy when it has one, the conventional name otherwise.
    public async Task<SqsQueue?> ResolveDeadLetterQueueAsync(string queue, CancellationToken cancellationToken)
    {
        var name = NameOf(queue);
        if (await TryResolveAsync(queue, cancellationToken) is { } source
            && await TryResolveRedriveTargetAsync(source, cancellationToken) is { } target)
            return target;

        return ConventionalDeadLetterName(name) is { } conventional ? await TryResolveAsync(conventional, cancellationToken) : null;
    }

    public async Task<IReadOnlyDictionary<string, string>> GetAttributesAsync(
        SqsQueue queue, IEnumerable<string> names, CancellationToken cancellationToken)
    {
        var response = await sqs.GetQueueAttributesAsync(
            new GetQueueAttributesRequest { QueueUrl = queue.Url, AttributeNames = [.. names] }, cancellationToken);

        return response.Attributes ?? [];
    }

    public async Task<string> ArnOfAsync(SqsQueue queue, CancellationToken cancellationToken)
    {
        var attributes = await GetAttributesAsync(queue, ["QueueArn"], cancellationToken);
        return attributes.TryGetValue("QueueArn", out var arn) && !string.IsNullOrEmpty(arn)
            ? arn
            : throw Failure(new ExternalServiceError
            {
                Message = $"Amazon SQS did not report the ARN of queue {queue.Name}.",
                Code = SqsErrors.ServiceFailure,
                ServiceName = "aws_sqs",
            });
    }

    public async Task<SqsQueue> CreateAsync(string name, Dictionary<string, string> attributes, CancellationToken cancellationToken)
    {
        try
        {
            var response = await sqs.CreateQueueAsync(new CreateQueueRequest { QueueName = name, Attributes = attributes }, cancellationToken);
            var queue = new SqsQueue(name, response.QueueUrl);
            Remember(queue, time.GetUtcNow());
            SqsLog.QueueCreated(logger, name);
            return queue;
        }
        catch (Exception exception) when (IsQueueExists(exception))
        {
            // Created by someone else with other attributes in the meantime: the queue that exists wins and is not modified.
            SqsLog.QueueKept(logger, name);
            if (await TryResolveAsync(name, cancellationToken) is { } existing)
                return existing;

            throw;
        }
    }

    private async Task<SqsQueue?> TryResolveRedriveTargetAsync(SqsQueue source, CancellationToken cancellationToken)
    {
        var attributes = await GetAttributesAsync(source, ["RedrivePolicy"], cancellationToken);
        if (!attributes.TryGetValue("RedrivePolicy", out var policy) || string.IsNullOrWhiteSpace(policy))
            return null;

        var arn = ReadDeadLetterTargetArn(policy);
        if (arn is null)
            return null;

        // A dead-letter queue is always in the account and region of its source queue, so its URL is the source's URL with another name.
        var name = arn[(arn.LastIndexOf(':') + 1)..];
        var queue = new SqsQueue(name, source.Url[..(source.Url.LastIndexOf('/') + 1)] + name);
        try
        {
            await GetAttributesAsync(queue, ["QueueArn"], cancellationToken);
        }
        catch (Exception exception) when (SqsErrors.IsQueueMissing(exception))
        {
            throw Failure(new MessagingConfigurationError
            {
                Message = $"The redrive policy of queue {source.Name} names a dead-letter queue, {name}, that does not exist.",
                Code = "DEAD_LETTER_QUEUE_MISSING",
            });
        }
        catch (Exception exception) when (!SqsErrors.IsCancelledBy(exception, cancellationToken))
        {
            // Whether the queue exists is a courtesy to the operator: a role that cannot read its attributes can still send to it.
        }

        Remember(queue, time.GetUtcNow());
        return queue;
    }

    private static string? ReadDeadLetterTargetArn(string policy)
    {
        try
        {
            using var document = JsonDocument.Parse(policy);
            return document.RootElement.TryGetProperty("deadLetterTargetArn", out var arn) && arn.ValueKind == JsonValueKind.String
                ? arn.GetString()
                : null;
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private Dictionary<string, string> DeadLetterAttributes(bool fifo)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VisibilityTimeout"] = Seconds(options.VisibilityTimeout),
            ["MessageRetentionPeriod"] = Seconds(options.DeadLetterRetention),
        };

        AddFifo(attributes, fifo);
        return attributes;
    }

    private Dictionary<string, string> SourceAttributes(bool fifo, string deadLetterArn, int maxDeliveryAttempts)
    {
        var maxReceiveCount = (int)Math.Clamp((long)Math.Max(1, maxDeliveryAttempts) * options.RedriveReceiveCountMultiplier, 1, 1000);
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["VisibilityTimeout"] = Seconds(options.VisibilityTimeout),
            ["RedrivePolicy"] = $$"""{"deadLetterTargetArn":"{{deadLetterArn}}","maxReceiveCount":{{maxReceiveCount.ToString(CultureInfo.InvariantCulture)}}}""",
        };

        AddFifo(attributes, fifo);
        return attributes;
    }

    private static void AddFifo(Dictionary<string, string> attributes, bool fifo)
    {
        if (!fifo)
            return;

        attributes["FifoQueue"] = "true";
        attributes["ContentBasedDeduplication"] = "false";
    }

    private static string Seconds(TimeSpan value) => ((int)Math.Ceiling(value.TotalSeconds)).ToString(CultureInfo.InvariantCulture);

    private static MessagingConfigurationError NoDeadLetterQueue(string name) => new()
    {
        Message = $"Queue {name} has no dead-letter queue: its redrive policy names none and no queue exists under the conventional name, "
            + "and creating queues is turned off.",
        Code = "DEAD_LETTER_QUEUE_MISSING",
    };

    private static bool IsQueueExists(Exception exception) =>
        exception is QueueNameExistsException
        || exception is Amazon.Runtime.AmazonServiceException { ErrorCode: { } code }
            && (code.Contains("QueueNameExists", StringComparison.OrdinalIgnoreCase) || code.Contains("QueueAlreadyExists", StringComparison.OrdinalIgnoreCase));

    private static SqsFailureException Failure(Error error) => new(error);

    private void Remember(SqsQueue queue, DateTimeOffset now)
    {
        if (_cache.Count >= CacheLimit)
        {
            foreach (var (name, entry) in _cache)
            {
                if (entry.Expires <= now)
                    _cache.TryRemove(name, out _);
            }

            if (_cache.Count >= CacheLimit)
                _cache.Clear();
        }

        _cache[queue.Name] = (queue, now + CacheLifetime);
    }
}
