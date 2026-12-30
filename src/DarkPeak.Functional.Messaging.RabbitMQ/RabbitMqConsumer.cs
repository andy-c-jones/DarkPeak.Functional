using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace DarkPeak.Functional.Messaging.RabbitMQ;

internal sealed partial class RabbitMqConsumer(
    RabbitMqTransport transport,
    IConnection connection,
    IChannel channel,
    ConsumeEndpoint endpoint,
    DeliveryProcessor process,
    ILogger logger) : IConsumerHandle
{
    // Only the pump changes the window. The client dispatches in order, with prefetch bounding the
    // number of outstanding entries; processors can complete in any order, including synchronously.
    private readonly Channel<Signal> _signals = Channel.CreateUnbounded<Signal>(new() { SingleReader = true });
    private readonly List<Entry> _window = [];
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _control = new();
    private readonly string _tag = Guid.NewGuid().ToString("N");
    private CancellationTokenSource _generation = new();
    private Task? _pump;
    private Task? _stopped;
    private bool _paused;
    private bool _subscribed;
    private bool _disconnected;
    private bool _draining;
    private bool _retrySettlement;
    private bool _faulted;
    private int _active;
    private volatile ConsumerHandleStatus _status = new(ConsumerState.Running, DateTimeOffset.UtcNow);

    private abstract record Signal;
    private sealed record Arrival(Entry Item) : Signal;
    private sealed record Completed(Entry Item, Disposition Result) : Signal;
    private sealed record Control(bool Pause, TaskCompletionSource Applied) : Signal;
    private sealed record Lost(bool Fatal) : Signal;
    private sealed record Recovered : Signal;
    private sealed record RetrySettlement : Signal;
    private sealed record Stop : Signal;

    private sealed class Entry(ulong tag, Delivery delivery)
    {
        internal ulong Tag => tag;
        internal Delivery Delivery { get; set; } = delivery;
        internal string Key => Delivery.OrderingKey ?? "";
        internal bool Started { get; set; }
        internal Disposition? Result { get; set; }
        internal bool Copied { get; set; }
    }

    public ConsumerHandleStatus Status => _status;

    internal async Task StartAsync(CancellationToken token)
    {
        await channel.BasicQosAsync(0, (ushort)endpoint.MaxConcurrency, global: false, token);
        connection.ConnectionShutdownAsync += OnDisconnected;
        connection.RecoverySucceededAsync += OnRecovered;
        await SubscribeAsync(token);
        _pump = RunAsync();
    }

    private async Task SubscribeAsync(CancellationToken token)
    {
        await channel.BasicConsumeAsync(endpoint.Queue, autoAck: false, _tag,
            new Receiver(channel, endpoint.Queue, this), token);
        _subscribed = true;
    }

    private sealed class Receiver(IChannel channel, string queue, RabbitMqConsumer owner) : AsyncDefaultBasicConsumer(channel)
    {
        public override Task HandleBasicDeliverAsync(string consumerTag, ulong deliveryTag, bool redelivered, string exchange,
            string routingKey, IReadOnlyBasicProperties properties, ReadOnlyMemory<byte> body, CancellationToken cancellationToken) =>
            owner.Post(new Arrival(new Entry(deliveryTag, RabbitMqEnvelope.Read(queue, properties, body, redelivered))));

        // Only the server's basic.cancel is fatal. A basic.cancel-ok from our own pause is expected.
        public override async Task HandleBasicCancelAsync(string consumerTag, CancellationToken cancellationToken)
        {
            await owner.Post(new Lost(Fatal: true));
            await base.HandleBasicCancelAsync(consumerTag, cancellationToken);
        }

        public override async Task HandleChannelShutdownAsync(object channel, ShutdownEventArgs reason)
        {
            await owner.Post(new Lost(reason.Initiator == ShutdownInitiator.Peer && reason.ReplyCode != Constants.ConnectionForced));
            await base.HandleChannelShutdownAsync(channel, reason);
        }
    }

    private Task OnDisconnected(object sender, ShutdownEventArgs args) => Post(new Lost(Fatal: false));
    private Task OnRecovered(object sender, AsyncEventArgs args) => Post(new Recovered());

    private Task Post(Signal signal)
    {
        _signals.Writer.TryWrite(signal);
        return Task.CompletedTask;
    }

    private async Task RunAsync()
    {
        // A preloaded queue can deliver before BasicConsumeAsync returns. Hand the caller its handle
        // even when a synchronous processor immediately hands back the first delivery.
        await Task.Yield();
        await foreach (var signal in _signals.Reader.ReadAllAsync())
        {
            switch (signal)
            {
                case Arrival(var item) when !_faulted:
                    _window.Add(item);
                    break;
                case Completed(var item, var result):
                    item.Result = result;
                    _active--;
                    if (_active == 0)
                        _draining = false;
                    break;
                case Control(var pause, var applied):
                    var was = _paused;
                    _paused = pause;
                    var failure = await ApplySubscriptionAsync();
                    if (failure is not null)
                        _paused = was;

                    UpdateStatus();
                    // The caller is told when the broker refused, so a pause or resume that did not happen is not reported as done.
                    if (failure is null)
                        applied.TrySetResult();
                    else
                        applied.TrySetException(failure);

                    break;
                case Lost(var fatal):
                    _faulted |= fatal;
                    _disconnected = true;
                    _draining = _active != 0;
                    _retrySettlement = false;
                    _window.Clear();
                    UpdateStatus();
                    await _generation.CancelAsync();
                    break;
                case Recovered when !_faulted:
                    _disconnected = false;
                    _generation.Dispose();
                    _generation = new CancellationTokenSource();
                    await ApplySubscriptionAsync();
                    UpdateStatus();
                    break;
                case RetrySettlement:
                    _retrySettlement = false;
                    break;
            }

            if (!_disconnected && !_retrySettlement)
            {
                await SettleReadyAsync();
                if (!_retrySettlement)
                    UpdateStatus();
                if (!_paused && !_draining && !_retrySettlement && !_stop.IsCancellationRequested)
                    Admit();
            }

            if (_stop.IsCancellationRequested && _active == 0)
                break;
        }
    }

    // Null when the subscription is as wanted (or there is nothing to change); the exception when the broker refused or the channel is gone.
    private async Task<Exception?> ApplySubscriptionAsync()
    {
        // Retain an ordered subscription: cancelling the single-active consumer while holding
        // deliveries promotes its standby, which could process later messages first.
        if (endpoint.Ordered || _disconnected || _stop.IsCancellationRequested)
            return null;

        try
        {
            if (_paused && _subscribed)
            {
                await channel.BasicCancelAsync(_tag);
                _subscribed = false;
            }
            else if (!_paused && !_subscribed)
            {
                await SubscribeAsync(_generation.Token);
            }

            return null;
        }
        catch (Exception ex) when (RabbitMqTransport.BrokerFailure(ex, _generation.Token))
        {
            _disconnected = true;
            _faulted = connection.IsOpen;
            SubscriptionFailed(logger, ex.GetType().Name);
            return ex;
        }
    }

    private void Admit()
    {
        var counts = new Dictionary<string, int>();
        foreach (var item in _window)
        {
            if (_active == endpoint.MaxConcurrency || _stop.IsCancellationRequested)
                return;
            if (endpoint.Ordered)
            {
                var count = counts.GetValueOrDefault(item.Key);
                counts[item.Key] = item.Result is Redeliver ? endpoint.MaxInFlightPerKey : count + 1;
                if (count >= endpoint.MaxInFlightPerKey)
                    continue;
            }

            if (!item.Started)
            {
                item.Started = true;
                _active++;
                _ = ProcessAsync(item, _generation.Token);
            }
        }
    }

    private async Task ProcessAsync(Entry item, CancellationToken token)
    {
        Disposition disposition;
        try
        {
            disposition = await process(item.Delivery, token)
                ?? throw new InvalidOperationException("The processor returned no disposition.");
        }
        catch (Exception ex)
        {
            ProcessorFailed(logger, ex.GetType().Name);
            disposition = new Redeliver(null);
        }

        await Post(new Completed(item, disposition));
    }

    private async Task SettleReadyAsync()
    {
        var blockedKeys = new HashSet<string>();
        for (var i = 0; i < _window.Count; i++)
        {
            var item = _window[i];
            if (endpoint.Ordered && !blockedKeys.Add(item.Key))
                continue;
            if (endpoint.Ordered && item.Result is Redeliver)
            {
                // Do not release a partial window to the tail of the queue. Drain this key's callbacks
                // and put the whole uncommitted suffix back at its head, retaining every broker tag.
                if (!_window.Any(other => other.Key == item.Key && other.Started && other.Result is null))
                {
                    foreach (var other in _window.Where(other => other.Key == item.Key && other.Started))
                    {
                        other.Started = false;
                        other.Result = null;
                        other.Delivery = other.Delivery with
                        {
                            DeliveryAttempt = (int)Math.Min(int.MaxValue, 1L + other.Delivery.DeliveryAttempt),
                        };
                    }
                }
                continue;
            }

            try
            {
                if (item.Result is not { } result)
                {
                    // basic.cancel and a final delivery can cross on the wire.
                    if (_paused && !endpoint.Ordered && !item.Started)
                    {
                        await channel.BasicNackAsync(item.Tag, multiple: false, requeue: true, _generation.Token);
                        _window.RemoveAt(i--);
                    }
                    continue;
                }

                if (result is not Acknowledge && !item.Copied)
                {
                    var copy = RabbitMqEnvelope.Copy(item.Delivery, result);
                    if (await transport.PublishAsync(copy, isCopy: true, _generation.Token) is Failure<Unit, Error>(var error))
                    {
                        RetryLater(error);
                        return;
                    }
                    item.Copied = true;
                }
                await channel.BasicAckAsync(item.Tag, multiple: false, _generation.Token);
            }
            catch (Exception ex) when (RabbitMqTransport.BrokerFailure(ex, _generation.Token))
            {
                RetryLater(new MessagingError { Message = $"RabbitMQ settlement failed ({ex.GetType().Name})." });
                return;
            }

            _window.RemoveAt(i--);
            blockedKeys.Remove(item.Key);
        }
    }

    private void RetryLater(Error error)
    {
        SettlementFailed(logger, error.GetType().Name);
        _retrySettlement = true;
        _status = new ConsumerHandleStatus(ConsumerState.Recovering, DateTimeOffset.UtcNow, error);
        _ = WakeAsync();
    }

    private async Task WakeAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), _stop.Token);
            await Post(new RetrySettlement());
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
            // Channel closure returns unacknowledged deliveries.
        }
    }

    private void UpdateStatus()
    {
        var state = _faulted ? ConsumerState.Faulted :
            _disconnected || _retrySettlement ? ConsumerState.Recovering :
            _paused ? ConsumerState.Paused : ConsumerState.Running;
        if (state == _status.State)
            return;

        Error? error = state switch
        {
            ConsumerState.Recovering => new MessagingError { Message = "RabbitMQ is recovering the connection." },
            ConsumerState.Faulted => new MessagingError { Message = "RabbitMQ cancelled the consumer or closed its channel." },
            _ => null,
        };
        _status = new ConsumerHandleStatus(state, DateTimeOffset.UtcNow, error);
        StateChanged(logger, state);
    }

    public Task PauseAsync(CancellationToken cancellationToken) => ControlAsync(true, cancellationToken);
    public Task ResumeAsync(CancellationToken cancellationToken) => ControlAsync(false, cancellationToken);

    private Task ControlAsync(bool pause, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_control)
        {
            if (_stopped is not null)
                return _stopped.WaitAsync(token);

            var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _signals.Writer.TryWrite(new Control(pause, applied));
            return applied.Task.WaitAsync(token);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (_control)
            return (_stopped ??= ShutdownAsync()).WaitAsync(cancellationToken);
    }

    private async Task ShutdownAsync()
    {
        await _stop.CancelAsync();
        await Post(new Stop());
        try
        {
            if (_pump is not null)
                await _pump;
        }
        finally
        {
            _signals.Writer.TryComplete();
            while (_signals.Reader.TryRead(out var signal))
                if (signal is Control control)
                    control.Applied.TrySetResult();
            connection.ConnectionShutdownAsync -= OnDisconnected;
            connection.RecoverySucceededAsync -= OnRecovered;
            await channel.DisposeAsync();
            _generation.Dispose();
            _stop.Dispose();
            _status = new ConsumerHandleStatus(ConsumerState.Stopped, DateTimeOffset.UtcNow);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync(CancellationToken.None);

    [LoggerMessage(303, LogLevel.Warning, "RabbitMQ processor failed ({ErrorType}); returning the delivery.")]
    private static partial void ProcessorFailed(ILogger logger, string errorType);

    [LoggerMessage(304, LogLevel.Error, "RabbitMQ settlement failed ({ErrorType}); retaining the unacknowledged delivery.")]
    private static partial void SettlementFailed(ILogger logger, string errorType);

    [LoggerMessage(305, LogLevel.Information, "RabbitMQ consumer entered {State}.")]
    private static partial void StateChanged(ILogger logger, ConsumerState state);

    [LoggerMessage(306, LogLevel.Error, "RabbitMQ subscription update failed ({ErrorType}).")]
    private static partial void SubscriptionFailed(ILogger logger, string errorType);
}
