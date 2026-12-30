using System.Collections.Concurrent;
using System.Diagnostics;
using DarkPeak.Functional.Extensions;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging;

/// <summary>Maps a message type to the queue it is published to.</summary>
internal sealed class PublisherRoutes(IReadOnlyDictionary<Type, string> routes)
{
    internal Result<string, Error> Resolve<TMessage>(string? destination) =>
        destination is not null
            ? Result.Success<string, Error>(destination)
            : routes.TryGetValue(typeof(TMessage), out var routed)
                ? Result.Success<string, Error>(routed)
                : Result.Failure<string, Error>(new PublishError
                {
                    Message = $"No destination is mapped for {typeof(TMessage).Name}.",
                    Code = "NO_ROUTE",
                });
}

/// <summary>Sends through a transport and turns an exception that escapes it into a failure Result; cancellation still propagates.</summary>
internal static class TransportCalls
{
    internal static async Task<Result<Unit, Error>> SendAsync(IMessageTransport transport, OutboundMessage outbound, CancellationToken cancellationToken)
    {
        try
        {
            return await transport.SendAsync(outbound, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Result.Failure<Unit, Error>(new PublishError
            {
                Message = $"The transport threw {exception.GetType().Name}.",
                Code = "TRANSPORT_EXCEPTION",
                Destination = outbound.Destination,
            });
        }
    }
}

internal sealed class MessagePublisher(
    IMessageTransport transport, IMessageSerializer serializer, PublisherRoutes routes, MessageTypeMap types, MessagingLoggers loggers)
    : IMessagePublisher
{
    private readonly ILogger _logger = loggers.Factory.CreateLogger(MessagingTelemetry.LoggerCategory);

    public async Task<Result<Unit, Error>> PublishAsync<TMessage>(
        TMessage message, PublishOptions? options = null, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var messageId = options?.MessageId ?? Guid.NewGuid().ToString("N");
        var destination = routes.Resolve<TMessage>(options?.Destination);
        var target = destination.GetValueOrDefault("(unrouted)");
        using var activity = MessagingTelemetry.StartPublish(transport.System, target, messageId);

        var result = await destination
            .Bind(resolved => serializer.Serialize(message).Map(body => new OutboundMessage
            {
                Destination = resolved,
                MessageId = messageId,
                Type = types.NameOf(typeof(TMessage)),
                CorrelationId = options?.CorrelationId ?? Activity.Current?.TraceId.ToString(),
                ContentType = serializer.ContentType,
                Body = body,
                Headers = MessagingTelemetry.Inject(activity),
                DeliverAfter = options?.DeliverAfter,
                OrderingKey = options?.OrderingKey,
            }))
            .BindAsync(outbound => TransportCalls.SendAsync(transport, outbound, cancellationToken))
            .RecordFailure(activity);

        var error = result is Failure<Unit, Error>(var failure) ? failure : null;
        MessagingTelemetry.RecordPublish(transport.System, target, Stopwatch.GetElapsedTime(started), error);
        if (error is null)
            MessagingLogMessages.MessagePublished(_logger, messageId, target);
        else
            MessagingLogMessages.PublishFailed(_logger, messageId, target, error.GetType().Name, error.Message);

        return result;
    }
}

internal sealed class MessageRequester(
    IMessageTransport transport,
    IRequestReplyTransport replies,
    IMessageSerializer serializer,
    PublisherRoutes routes,
    MessageTypeMap types,
    TimeProvider time,
    MessagingLoggers loggers) : IMessageRequester, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource<Delivery>> _pending = new();
    private readonly SemaphoreSlim _opening = new(1, 1);
    private readonly ILogger _logger = loggers.Factory.CreateLogger(MessagingTelemetry.LoggerCategory);
    private IReplyChannel? _channel;

    public async Task<Result<TResponse, Error>> RequestAsync<TRequest, TResponse>(
        TRequest request, RequestOptions? options = null, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        var result = await SendAndWaitAsync<TRequest, TResponse>(request, options, cancellationToken);
        MessagingTelemetry.RecordRequest(
            transport.System, options?.Destination ?? routes.Resolve<TRequest>(null).GetValueOrDefault("(unrouted)"), Stopwatch.GetElapsedTime(started),
            result is Failure<TResponse, Error>(var failure) ? failure : null);
        return result;
    }

    private async Task<Result<TResponse, Error>> SendAndWaitAsync<TRequest, TResponse>(
        TRequest request, RequestOptions? options, CancellationToken cancellationToken)
    {
        var timeout = options?.Timeout ?? TimeSpan.FromSeconds(30);
        var correlationId = Guid.NewGuid().ToString("N");
        var destination = routes.Resolve<TRequest>(options?.Destination);
        using var activity = MessagingTelemetry.StartPublish(transport.System, destination.GetValueOrDefault("(unrouted)"), correlationId);

        var prepared = destination.Bind(target => serializer.Serialize(request).Map(body => (Target: target, Body: body)));
        if (prepared is not Success<(string Target, ReadOnlyMemory<byte> Body), Error>(var (target, bytes)))
            return Result.Failure<TResponse, Error>(((Failure<(string Target, ReadOnlyMemory<byte> Body), Error>)prepared).Error);

        var opened = await ChannelAsync(cancellationToken);
        if (opened is not Success<IReplyChannel, Error>(var channel))
            return Result.Failure<TResponse, Error>(((Failure<IReplyChannel, Error>)opened).Error);

        var waiting = new TaskCompletionSource<Delivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[correlationId] = waiting;
        try
        {
            var sent = await TransportCalls.SendAsync(
                transport,
                new OutboundMessage
                {
                    Destination = target,
                    MessageId = correlationId,
                    Type = types.NameOf(typeof(TRequest)),
                    CorrelationId = correlationId,
                    ContentType = serializer.ContentType,
                    Body = bytes,
                    Headers = MessagingTelemetry.Inject(activity),
                    ReplyTo = channel.Address,
                },
                cancellationToken);

            if (sent is Failure<Unit, Error>(var failed))
                return Result.Failure<TResponse, Error>(failed).RecordFailure(activity);

            var reply = await waiting.Task.WaitAsync(timeout, time, cancellationToken);
            return reply.Headers.GetValueOrDefault(MessagingHeaders.ReplyStatus) == "error"
                ? serializer.Deserialize<Error>(reply.Body).Bind(error => Result.Failure<TResponse, Error>(error))
                : serializer.Deserialize<TResponse>(reply.Body);
        }
        catch (TimeoutException)
        {
            MessagingLogMessages.RequestTimedOut(_logger, target, timeout.TotalMilliseconds);
            return Result.Failure<TResponse, Error>(new TimeoutError
            {
                Message = $"No reply to {typeof(TRequest).Name} within {timeout}.",
                Code = "REPLY_TIMEOUT",
                Timeout = timeout,
            }).RecordFailure(activity);
        }
        finally
        {
            _pending.TryRemove(correlationId, out _);
        }
    }

    private async Task<Result<IReplyChannel, Error>> ChannelAsync(CancellationToken cancellationToken)
    {
        await _opening.WaitAsync(cancellationToken);
        try
        {
            if (_channel is not null)
                return Result.Success<IReplyChannel, Error>(_channel);

            var opened = await OpenAsync(cancellationToken);
            if (opened is Success<IReplyChannel, Error>(var channel))
                _channel = channel;

            return opened;
        }
        finally
        {
            _opening.Release();
        }
    }

    private async Task<Result<IReplyChannel, Error>> OpenAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await replies.OpenReplyChannelAsync(OnReply, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return Result.Failure<IReplyChannel, Error>(new PublishError
            {
                Message = $"The transport threw {exception.GetType().Name} while opening the reply channel.",
                Code = "TRANSPORT_EXCEPTION",
            });
        }
    }

    // A reply that nobody waits for any more (the request timed out) is acknowledged and dropped.
    private Task<Disposition> OnReply(Delivery delivery, CancellationToken cancellationToken)
    {
        if (delivery.CorrelationId is { } id && _pending.TryRemove(id, out var waiting))
            waiting.TrySetResult(delivery);
        else
            MessagingLogMessages.LateReplyDropped(_logger, delivery.CorrelationId ?? "(none)");

        return Task.FromResult<Disposition>(new Acknowledge());
    }

    public async ValueTask DisposeAsync()
    {
        if (_channel is not null)
            await _channel.DisposeAsync();
    }
}
