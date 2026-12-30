using System.Collections.Concurrent;
using System.Globalization;
using Amazon.SQS;
using Amazon.SQS.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DarkPeak.Functional.Messaging.AmazonSqs;

/// <summary>
/// The Amazon SQS transport. One instance is every capability a transport has: it sends and consumes messages
/// (<see cref="IMessageTransport"/>), opens private reply queues (<see cref="IRequestReplyTransport"/>) and reads and moves dead letters
/// (<see cref="IDeadLetterTransport"/>). <c>UseAmazonSqs()</c> registers it once and under all three interfaces.
/// </summary>
/// <remarks>
/// <para>
/// A destination is a queue name, or a queue URL. A consumer creates its queue and the queue's dead-letter queue when they do not exist (see
/// <see cref="SqsOptions.CreateTopology"/>), and never changes a queue that does; a sender never creates one. A queue whose name ends with
/// <c>.fifo</c> is a FIFO queue: its messages are grouped by <see cref="OutboundMessage.OrderingKey"/>, and a consumer asked for
/// <see cref="ConsumeEndpoint.Ordered"/> keeps up to <see cref="ConsumeEndpoint.MaxInFlightPerKey"/> messages of a key in flight, at most 10.
/// </para>
/// <para>
/// A message keeps its identity, type, correlation id, content type, reply address, ordering key and headers in one message attribute
/// (<c>darkpeak-headers</c>), so any header name and value is carried as it is. A body that is text SQS accepts travels as text and any other
/// body as Base64. The delivery attempt is SQS's receive count, which also counts a receive that handed the message back unprocessed.
/// </para>
/// <para>
/// Settlement never republishes. <see cref="Acknowledge"/> deletes the message, <see cref="Redeliver"/> changes its visibility (to the delay, or
/// to zero) so that it keeps its place and its count, and <see cref="DeadLetter"/> copies it to the dead-letter queue and deletes the original
/// only once the copy is confirmed. A delivery delay on a send is SQS's <c>DelaySeconds</c>: up to 15 minutes, and not on a FIFO queue, where
/// the send fails with <see cref="PublishError.DeliverAfterUnsupportedCode"/>.
/// </para>
/// </remarks>
public sealed class SqsTransport : IMessageTransport, IRequestReplyTransport, IDeadLetterTransport, IAsyncDisposable
{
    private const int MaxDelaySeconds = 900;
    private const int MaxBatchEntries = 10;

    private readonly SqsContext _context;
    private readonly bool _ownsClient;
    private readonly SqsDeadLetters _deadLetters;
    private readonly SqsReplyQueues _replies;
    private readonly ConcurrentDictionary<SqsConsumer, byte> _consumers = new();
    private int _disposed;

    /// <summary>Initializes a new instance of the <see cref="SqsTransport"/> class over a client that the caller owns.</summary>
    /// <param name="client">The Amazon SQS client. The transport never disposes it.</param>
    /// <param name="options">The settings; <c>null</c> uses the defaults.</param>
    /// <param name="loggerFactory">Creates the logger, <c>DarkPeak.Functional.Messaging.AmazonSqs</c>; <c>null</c> logs nothing.</param>
    /// <param name="timeProvider">The clock; <c>null</c> uses the system clock.</param>
    public SqsTransport(IAmazonSQS client, SqsOptions? options = null, ILoggerFactory? loggerFactory = null, TimeProvider? timeProvider = null)
        : this(client, options, loggerFactory, timeProvider, ownsClient: false)
    {
    }

    internal SqsTransport(IAmazonSQS client, SqsOptions? options, ILoggerFactory? loggerFactory, TimeProvider? timeProvider, bool ownsClient)
    {
        ArgumentNullException.ThrowIfNull(client);
        options ??= new SqsOptions();
        if (options.Validate() is { } problem)
            throw new ArgumentException(problem, nameof(options));

        var time = timeProvider ?? TimeProvider.System;
        var logger = loggerFactory?.CreateLogger("DarkPeak.Functional.Messaging.AmazonSqs") ?? NullLogger.Instance;
        var queues = new SqsQueues(client, options, time, logger);
        _context = new SqsContext(client, options, time, logger, queues);
        _ownsClient = ownsClient;
        _deadLetters = new SqsDeadLetters(_context);
        _replies = new SqsReplyQueues(_context);
    }

    /// <inheritdoc />
    public string System => "aws_sqs";

    internal IAmazonSQS Client => _context.Sqs;

    internal bool OwnsClient => _ownsClient;

    /// <inheritdoc />
    public async Task<Result<Unit, Error>> SendAsync(OutboundMessage message, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(message);
        var destination = message.Destination;
        try
        {
            var (prepared, refused) = Prepare(message);
            if (refused is not null)
                return Result.Failure<Unit, Error>(refused);

            if (await _context.Queues.TryResolveAsync(destination, cancellationToken) is not { } queue)
                return Result.Failure<Unit, Error>(NotFound(destination));

            return await SendOneAsync(queue, prepared!, destination, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Result.Failure<Unit, Error>(Failure(exception, destination));
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Result<Unit, Error>>> SendBatchAsync(
        IReadOnlyList<OutboundMessage> messages, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(messages);
        var results = new Result<Unit, Error>[messages.Count];
        var pending = new List<(int Index, string Destination, Prepared Prepared)>(messages.Count);
        for (var i = 0; i < messages.Count; i++)
        {
            try
            {
                var (prepared, refused) = Prepare(messages[i]);
                if (refused is not null)
                    results[i] = Result.Failure<Unit, Error>(refused);
                else
                    pending.Add((i, messages[i].Destination, prepared!));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                results[i] = Result.Failure<Unit, Error>(Failure(exception, messages[i].Destination));
            }
        }

        foreach (var destination in pending.GroupBy(static item => item.Destination, StringComparer.Ordinal))
        {
            var items = destination.ToList();
            try
            {
                if (await _context.Queues.TryResolveAsync(destination.Key, cancellationToken) is not { } queue)
                {
                    foreach (var item in items)
                        results[item.Index] = Result.Failure<Unit, Error>(NotFound(destination.Key));

                    continue;
                }

                await SendChunksAsync(queue, destination.Key, items, results, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception exception)
            {
                foreach (var item in items.Where(item => results[item.Index] is null))
                    results[item.Index] = Result.Failure<Unit, Error>(Failure(exception, destination.Key));
            }
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<Result<IConsumerHandle, Error>> StartConsumingAsync(
        ConsumeEndpoint endpoint, DeliveryProcessor process, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(process);
        if (endpoint.MaxConcurrency < 1 || endpoint.MaxInFlightPerKey < 1)
            return Result.Failure<IConsumerHandle, Error>(new MessagingConfigurationError
            {
                Message = "MaxConcurrency and MaxInFlightPerKey must be at least 1.",
                Code = "INVALID_ENDPOINT",
            });

        if (Volatile.Read(ref _disposed) == 1)
            return Result.Failure<IConsumerHandle, Error>(SqsErrors.TransportDisposed());

        try
        {
            var (source, deadLetters) = await _context.Queues.PrepareConsumerAsync(endpoint, cancellationToken);
            var consumer = new SqsConsumer(_context, endpoint, process, source, deadLetters, _context.Options.ReceiveWait);
            _consumers[consumer] = 0;
            if (Volatile.Read(ref _disposed) == 1)
            {
                // Disposal began while the queues were being prepared, and it has already gone through the consumers it knew.
                await consumer.DisposeAsync();
                return Result.Failure<IConsumerHandle, Error>(SqsErrors.TransportDisposed());
            }

            consumer.Start();
            return Result.Success<IConsumerHandle, Error>(consumer);
        }
        catch (SqsFailureException failure)
        {
            return Result.Failure<IConsumerHandle, Error>(failure.Error);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            return Result.Failure<IConsumerHandle, Error>(SqsErrors.ToError(exception, "starting a consumer", endpoint.Queue));
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// The channel owns one private queue, <c>darkpeak-reply-&lt;id&gt;</c>, created here (it needs <c>sqs:CreateQueue</c>, and
    /// <c>sqs:TagQueue</c> for the tags that let a crashed instance's queue be swept) and deleted when the channel is disposed. The address
    /// is the queue name; there is no session.
    /// </remarks>
    public Task<Result<IReplyChannel, Error>> OpenReplyChannelAsync(DeliveryProcessor onReply, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(onReply);
        return _replies.OpenAsync(onReply, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A peek receives the messages of the dead-letter queue and gives them back at once, so it hides them for a moment. A FIFO dead-letter
    /// queue hands out at most 10 messages of a message group per call.
    /// </remarks>
    public Task<Result<IReadOnlyList<DeadLetteredMessage>, Error>> PeekDeadLettersAsync(
        string queue, int max, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return _deadLetters.PeekAsync(queue, max, cancellationToken);
    }

    /// <inheritdoc />
    /// <remarks>
    /// A lease hides the message for <see cref="SqsOptions.DeadLetterLease"/> and the transport extends it until the lease is removed or
    /// released, for up to <see cref="SqsOptions.MaxDeadLetterLease"/>.
    /// </remarks>
    public Task<Result<IReadOnlyList<IDeadLetterLease>, Error>> ReceiveDeadLettersAsync(
        string queue, int max, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(queue);
        return _deadLetters.TakeAsync(queue, max, cancellationToken);
    }

    /// <summary>
    /// Stops every consumer this transport started, closes its reply channels (deleting their queues) and releases its dead-letter leases. The
    /// client is disposed only when the transport created it.
    /// </summary>
    /// <returns>A task that completes once everything has stopped.</returns>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
            return;

        foreach (var consumer in _consumers.Keys)
            await consumer.DisposeAsync();

        await _replies.DisposeAsync();
        await _deadLetters.DisposeAsync();
        if (_ownsClient)
            _context.Sqs.Dispose();
    }

    private sealed record Prepared(SqsPacked Packed, string? GroupId, string? DeduplicationId, int? DelaySeconds);

    private (Prepared? Prepared, PublishError? Refused) Prepare(OutboundMessage message)
    {
        var destination = message.Destination;
        var fifo = SqsQueues.NameOf(destination).EndsWith(".fifo", StringComparison.Ordinal);
        int? delay = null;
        if (message.DeliverAfter is { } wait && wait > TimeSpan.Zero)
        {
            if (fifo)
                return (null, SqsErrors.Publish(
                    destination,
                    PublishError.DeliverAfterUnsupportedCode,
                    $"A FIFO queue cannot hold a single message back, so {destination} cannot honour a delivery delay."));

            if (wait > TimeSpan.FromSeconds(MaxDelaySeconds))
                return (null, SqsErrors.Publish(
                    destination,
                    PublishError.DeliverAfterUnsupportedCode,
                    $"SQS holds a message back for at most {MaxDelaySeconds} seconds, so {destination} cannot honour a delay of {wait}."));

            delay = (int)Math.Ceiling(wait.TotalSeconds);
        }

        string? group = null, deduplication = null;
        if (fifo)
        {
            if (string.IsNullOrEmpty(message.OrderingKey))
                return (null, SqsErrors.Publish(
                    destination,
                    SqsErrors.OrderingKeyRequired,
                    $"The FIFO queue {destination} needs an ordering key: its message group."));

            group = SqsEnvelope.BrokerId(message.OrderingKey);
            deduplication = SqsEnvelope.DeduplicationId(message.MessageId, SqsEnvelope.ReplayCount(message.Headers));
        }

        SqsPacked packed;
        try
        {
            packed = SqsEnvelope.Pack(message);
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException)
        {
            return (null, SqsErrors.Publish(destination, "INVALID_MESSAGE", "The message has a header or an identifier that cannot be written."));
        }

        if (packed.Size > _context.Options.MaxMessageBytes)
            return (null, SqsErrors.Publish(
                destination,
                SqsErrors.MessageTooLarge,
                $"The message is {packed.Size} bytes with its attributes, more than the {_context.Options.MaxMessageBytes} the transport sends."));

        return (new Prepared(packed, group, deduplication, delay), null);
    }

    private async Task<Result<Unit, Error>> SendOneAsync(
        SqsQueue queue, Prepared prepared, string destination, CancellationToken cancellationToken)
    {
        var request = new SendMessageRequest
        {
            QueueUrl = queue.Url,
            MessageBody = prepared.Packed.Body,
            MessageAttributes = prepared.Packed.Attributes,
            DelaySeconds = prepared.DelaySeconds,
            MessageGroupId = prepared.GroupId,
            MessageDeduplicationId = prepared.DeduplicationId,
        };

        try
        {
            await _context.Sqs.SendMessageAsync(request, cancellationToken);
            return Result.Success<Unit, Error>(Unit.Value);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            if (SqsErrors.IsQueueMissing(exception))
                _context.Queues.Forget(destination);

            var error = SqsErrors.ToPublishError(exception, destination);
            SqsLog.SendRejected(_context.Logger, queue.Name, error.Code ?? SqsErrors.SendFailed);
            return Result.Failure<Unit, Error>(error);
        }
    }

    private async Task SendChunksAsync(
        SqsQueue queue,
        string destination,
        List<(int Index, string Destination, Prepared Prepared)> items,
        Result<Unit, Error>[] results,
        CancellationToken cancellationToken)
    {
        var budget = _context.Options.MaxMessageBytes;
        var chunk = new List<(int Index, string Destination, Prepared Prepared)>(MaxBatchEntries);
        var size = 0;
        foreach (var item in items)
        {
            if (chunk.Count > 0 && (chunk.Count == MaxBatchEntries || size + item.Prepared.Packed.Size > budget))
            {
                await SendChunkAsync(queue, destination, chunk, results, cancellationToken);
                chunk.Clear();
                size = 0;
            }

            chunk.Add(item);
            size += item.Prepared.Packed.Size;
        }

        if (chunk.Count > 0)
            await SendChunkAsync(queue, destination, chunk, results, cancellationToken);
    }

    private async Task SendChunkAsync(
        SqsQueue queue,
        string destination,
        List<(int Index, string Destination, Prepared Prepared)> chunk,
        Result<Unit, Error>[] results,
        CancellationToken cancellationToken)
    {
        if (chunk.Count == 1)
        {
            results[chunk[0].Index] = await SendOneAsync(queue, chunk[0].Prepared, destination, cancellationToken);
            return;
        }

        var request = new SendMessageBatchRequest
        {
            QueueUrl = queue.Url,
            Entries =
            [
                .. chunk.Select((item, index) => new SendMessageBatchRequestEntry
                {
                    Id = index.ToString(CultureInfo.InvariantCulture),
                    MessageBody = item.Prepared.Packed.Body,
                    MessageAttributes = item.Prepared.Packed.Attributes,
                    DelaySeconds = item.Prepared.DelaySeconds,
                    MessageGroupId = item.Prepared.GroupId,
                    MessageDeduplicationId = item.Prepared.DeduplicationId,
                }),
            ],
        };

        SendMessageBatchResponse response;
        try
        {
            response = await _context.Sqs.SendMessageBatchAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (SqsErrors.IsBatchTooLong(exception))
        {
            // Too much for one request after all: the messages go one by one, in order.
            foreach (var item in chunk)
                results[item.Index] = await SendOneAsync(queue, item.Prepared, destination, cancellationToken);

            return;
        }
        catch (Exception exception)
        {
            if (SqsErrors.IsQueueMissing(exception))
                _context.Queues.Forget(destination);

            var error = SqsErrors.ToPublishError(exception, destination);
            SqsLog.SendRejected(_context.Logger, queue.Name, error.Code ?? SqsErrors.SendFailed);
            foreach (var item in chunk)
                results[item.Index] = Result.Failure<Unit, Error>(error);

            return;
        }

        foreach (var sent in response.Successful ?? [])
        {
            if (Slot(sent.Id, chunk.Count) is { } index)
                results[chunk[index].Index] = Result.Success<Unit, Error>(Unit.Value);
        }

        foreach (var failed in response.Failed ?? [])
        {
            if (Slot(failed.Id, chunk.Count) is not { } index)
                continue;

            var reported = failed.Code is { Length: > 0 } code ? SqsErrors.Sanitized(code) : SqsErrors.SendFailed;
            var error = SqsErrors.Publish(destination, reported, $"Amazon SQS did not accept the message for {destination} ({reported}).");
            SqsLog.SendRejected(_context.Logger, queue.Name, reported);
            results[chunk[index].Index] = Result.Failure<Unit, Error>(error);
        }

        // A message the response says nothing about was not confirmed.
        foreach (var item in chunk)
        {
            results[item.Index] ??= Result.Failure<Unit, Error>(
                SqsErrors.Publish(destination, SqsErrors.SendFailed, $"Amazon SQS did not confirm the message for {destination}."));
        }
    }

    private static int? Slot(string? id, int count) =>
        int.TryParse(id, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < count ? index : null;

    private static PublishError NotFound(string destination) =>
        SqsErrors.Publish(destination, SqsErrors.QueueNotFound, $"The SQS queue {destination} does not exist.");

    private static PublishError Failure(Exception exception, string destination) => SqsErrors.ToPublishError(exception, destination);
}
