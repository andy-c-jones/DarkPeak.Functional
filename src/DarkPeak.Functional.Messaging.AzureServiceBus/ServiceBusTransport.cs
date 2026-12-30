using System.Collections.Concurrent;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace DarkPeak.Functional.Messaging.AzureServiceBus;

/// <summary>
/// The Azure Service Bus transport: one singleton that is the <see cref="IMessageTransport"/>, the <see cref="IRequestReplyTransport"/> and the
/// <see cref="IDeadLetterTransport"/>. Register it with <c>UseAzureServiceBus</c>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Entities are yours.</b> The transport never creates, updates or deletes a queue. A queue, its dead-letter sub-queue, the session-enabled queue
/// an ordered consumer reads and the reply queue (<see cref="ServiceBusTransportOptions.ReplyQueue"/>, session-enabled, with a short time to live) are
/// provisioned by you with the lock duration, the maximum delivery count and the duplicate detection that suit them. A missing entity makes a send fail
/// with a <see cref="PublishError"/> and makes <c>StartConsumingAsync</c> fail with a <see cref="MessagingConfigurationError"/>.
/// </para>
/// <para>
/// <b>Receiving.</b> Each consumer runs its own receive loop over a <see cref="ServiceBusReceiver"/> (or, for an ordered endpoint, a
/// <see cref="ServiceBusSessionReceiver"/>), not the SDK's processors: the loop bounds the deliveries in flight, enters the processor in sequence order
/// for a window of messages of one ordering key, renews locks, and settles the <see cref="Disposition"/> the processor returns.
/// </para>
/// <para>
/// <b>Settlement.</b> <see cref="Acknowledge"/> completes the message. An immediate <see cref="Redeliver"/> abandons it, which increments the broker's
/// delivery count. A delayed <see cref="Redeliver"/> first schedules a copy (a new broker-level message id, so that duplicate detection cannot swallow it,
/// with the logical id and the next attempt in application properties) and completes the original only once the broker has confirmed the copy: a
/// crash in between duplicates the message and never loses it. When the copy cannot be scheduled the original is left alone and the broker returns it when
/// its lock lapses. A <see cref="DeadLetter"/> moves the message to the dead-letter sub-queue with the reason, and the type and the message of the failure
/// (the cause under any retry or permanent wrapper, with the text of an unexpected exception replaced, as the other transports record it). On an ordered
/// endpoint a <see cref="Redeliver"/> is a handback and is abandoned in place; it never becomes a copy, and a message that could not be settled (a complete,
/// an abandon or a dead-lettering the broker did not confirm) makes the consumer release the session once what is in flight has finished, so that the
/// message comes back first and nothing newer is processed past it.
/// </para>
/// <para>
/// <b>Logging.</b> The events 401 to 499 name the queue, the logical message id, the attempt and the failure reason. They never carry a payload, a header
/// value, a session id, an ordering key, a correlation id or the text of an SDK exception.
/// </para>
/// </remarks>
public sealed partial class ServiceBusTransport : IMessageTransport, IRequestReplyTransport, IDeadLetterTransport, IAsyncDisposable
{
    private readonly ServiceBusClient _client;
    private readonly ServiceBusTransportOptions _options;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly bool _ownsClient;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ConcurrentDictionary<string, ServiceBusSender> _senders = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ConsumerEngine, byte> _consumers = new();
    private readonly ServiceBusContext _context;
    private readonly Lock _disposeGate = new();
    private Task? _disposal;
    private volatile bool _disposing;

    /// <summary>Creates the transport over a Service Bus client.</summary>
    /// <param name="client">The client every sender and receiver is created from.</param>
    /// <param name="options">The options, or <c>null</c> for the defaults.</param>
    /// <param name="logger">The logger, or <c>null</c> for none; the transport logs the events 401 to 499.</param>
    /// <param name="timeProvider">The clock timers and timestamps use, or <c>null</c> for <see cref="TimeProvider.System"/>.</param>
    /// <param name="ownsClient">Whether disposing the transport also disposes <paramref name="client"/>.</param>
    public ServiceBusTransport(
        ServiceBusClient client,
        ServiceBusTransportOptions? options = null,
        ILogger? logger = null,
        TimeProvider? timeProvider = null,
        bool ownsClient = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        _options = options ?? new ServiceBusTransportOptions();
        _options.Validate();
        _client = client;
        _time = timeProvider ?? TimeProvider.System;
        _logger = logger ?? NullLogger.Instance;
        _ownsClient = ownsClient;
        _context = new ServiceBusContext(_client, _options, _time, _logger, SenderFor, _lifetime.Token);
    }

    /// <inheritdoc />
    public string System => "servicebus";

    /// <summary>Stops every consumer and reply channel, closes the senders, and disposes the client when the transport created it.</summary>
    /// <returns>A task that completes once the transport is disposed; calling it again returns the same task.</returns>
    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            _disposing = true;
            _disposal ??= DisposeCoreAsync();
            return new ValueTask(_disposal);
        }
    }

    private async Task DisposeCoreAsync()
    {
        await _lifetime.CancelAsync();
        await Task.WhenAll(_consumers.Keys.Select(consumer => consumer.DisposeAsync().AsTask()));

        foreach (var (queue, sender) in _senders)
        {
            try
            {
                await sender.CloseAsync();
            }
            catch (Exception exception)
            {
                _logger.LinkCloseFailed(queue, ServiceBusFailures.Reason(exception));
            }
        }

        _senders.Clear();
        if (_ownsClient)
            await _client.DisposeAsync();
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposing, this);

    // A consumer is registered, and started, under the gate that sets _disposing, so disposal always sees a consumer that was started and never one that is
    // still on its way: a start that was already awaiting the broker when the disposal began is refused here instead of leaking a running consumer.
    private void Register(ConsumerEngine consumer)
    {
        lock (_disposeGate)
        {
            ThrowIfDisposed();
            _consumers.TryAdd(consumer, 0);
            consumer.Start();
        }
    }

    private ServiceBusSender SenderFor(string queue) =>
        _senders.GetOrAdd(queue, static (name, client) => client.CreateSender(name), _client);

    private void Closed(ConsumerEngine consumer) => _consumers.TryRemove(consumer, out _);
}
