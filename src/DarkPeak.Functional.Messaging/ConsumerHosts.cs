using System.Diagnostics;
using DarkPeak.Functional.Extensions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace DarkPeak.Functional.Messaging;

/// <summary>
/// Everything a consumer host needs from the container, resolved once. Registering it as a service means <c>ValidateOnBuild</c> checks it,
/// including the transport and the serializer, even though the hosts themselves are created by factories.
/// </summary>
internal sealed class ConsumerServices(
    IMessageTransport transport,
    ConsumerRegistry registry,
    IServiceScopeFactory scopes,
    IMessageSerializer serializer,
    MessageTypeMap types,
    TimeProvider time,
    MessagingLoggers loggers)
{
    internal IMessageTransport Transport { get; } = transport;

    internal ConsumerRegistry Registry { get; } = registry;

    internal IServiceScopeFactory Scopes { get; } = scopes;

    internal IMessageSerializer Serializer { get; } = serializer;

    internal MessageTypeMap Types { get; } = types;

    internal TimeProvider Time { get; } = time;

    internal ILoggerFactory Loggers { get; } = loggers.Factory;
}

/// <summary>The logger factory of the application, or none when the container has no logging (a test, a console tool).</summary>
internal sealed class MessagingLoggers(IEnumerable<ILoggerFactory> factories)
{
    internal ILoggerFactory Factory { get; } = factories.FirstOrDefault() ?? Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance;
}

/// <summary>Starts a consumer on the transport, keeps it running and stops it gracefully; subclasses say how one delivery is handled.</summary>
internal abstract class ConsumerHost : BackgroundService
{
    private readonly ConsumerGate _gate;

    protected ConsumerHost(ConsumerServices services, ConsumerOptions options)
    {
        Services = services;
        Options = options;
        Logger = services.Loggers.CreateLogger(MessagingTelemetry.LoggerCategory);
        _gate = services.Registry.Register(options.ConsumerName, options.Queue);
    }

    protected ConsumerServices Services { get; }

    protected ConsumerOptions Options { get; }

    protected ILogger Logger { get; }

    protected IMessageTransport Transport => Services.Transport;

    /// <summary>The runtime of the running consumer; set before the transport starts delivering.</summary>
    protected DeliveryRuntime Runtime { get; private set; } = null!;

    /// <summary>Cancelled when a stopping consumer has waited out its grace period; work that belongs to no single delivery stops with it.</summary>
    protected CancellationToken GraceExceeded { get; private set; }

    /// <summary>How many deliveries the transport may have in the processor at once.</summary>
    protected virtual int EndpointConcurrency => Options.MaxConcurrency;

    /// <summary>How many deliveries of one ordering key the transport may have in the processor at once on an ordered endpoint.</summary>
    protected virtual int MaxInFlightPerKey => 1;

    protected abstract Task<Disposition> ProcessAsync(Delivery delivery, DeliveryRuntime runtime, CancellationToken abort);

    public override string ToString() => $"consumer {Options.ConsumerName}";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var runtime = new DeliveryRuntime(Options, Transport.System, _gate, Services.Time, Logger);
        Runtime = runtime;

        using var abortInFlight = new CancellationTokenSource();
        GraceExceeded = abortInFlight.Token;
        await using var _ = stoppingToken.Register(() => abortInFlight.CancelAfter(Options.ShutdownGracePeriod));

        var started = await Transport.StartConsumingAsync(
            new ConsumeEndpoint
            {
                Queue = Options.Queue,
                Name = Options.ConsumerName,
                MaxConcurrency = EndpointConcurrency,
                Ordered = Options.Ordered,
                MaxInFlightPerKey = MaxInFlightPerKey,
                MaxDeliveryAttempts = Options.MaxDeliveryAttempts,
            },
            (delivery, transportToken) => HandleAsync(delivery, runtime, abortInFlight.Token, transportToken),
            stoppingToken);

        if (started is not Success<IConsumerHandle, Error>(var handle))
        {
            var error = ((Failure<IConsumerHandle, Error>)started).Error;
            MessagingLogMessages.TransportFaulted(Logger, Options.ConsumerName, Options.Queue, error.GetType().Name, error.Message);
            throw new InvalidOperationException($"Consumer {Options.ConsumerName} could not start on {Options.Queue}: {error.Message}");
        }

        _gate.Attach(handle);
        MessagingLogMessages.ConsumerStarted(Logger, Options.ConsumerName, Options.Queue, Options.MaxConcurrency, Options.Ordered);
        try
        {
            await Task.Delay(System.Threading.Timeout.Infinite, stoppingToken);
        }
        catch (OperationCanceledException)
        {
        }

        // From here on nothing may act on the handle: it is about to be stopped and disposed.
        _gate.Detach();
        await handle.StopAsync(CancellationToken.None);
        if (abortInFlight.IsCancellationRequested)
            MessagingLogMessages.ShutdownGraceExceeded(Logger, Options.ConsumerName, Options.ShutdownGracePeriod.TotalMilliseconds);

        await handle.DisposeAsync();
        MessagingLogMessages.ConsumerStopped(Logger, Options.ConsumerName);
    }

    private async Task<Disposition> HandleAsync(
        Delivery delivery, DeliveryRuntime runtime, CancellationToken graceExceeded, CancellationToken transportToken)
    {
        // The transport's token means "abandon this delivery" (lock lost, partition revoked); the grace period is the runtime's own.
        // Either one makes the handler stop and the message go back.
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(graceExceeded, transportToken);
        try
        {
            return await ProcessAsync(delivery, runtime, linked.Token);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
            return new Redeliver(null);
        }
        catch (Exception exception)
        {
            // Nothing a message does may take the consumer down or lose the message.
            MessagingLogMessages.DispositionFailed(Logger, exception, delivery.MessageId, delivery.Source);
            return new Redeliver(Options.RedeliveryBackoff(delivery.DeliveryAttempt));
        }
    }
}

/// <summary>One host for one queue and any number of message types.</summary>
internal sealed class DispatchingConsumerHost(ConsumerServices services, ConsumerOptions options, IReadOnlyList<IRoute> routes)
    : ConsumerHost(services, options)
{
    private readonly Dictionary<Type, IRoute> _routes = routes.ToDictionary(route => route.MessageType);

    protected override Task<Disposition> ProcessAsync(Delivery delivery, DeliveryRuntime runtime, CancellationToken abort) =>
        runtime.ProcessAsync(delivery, abort, context =>
        {
            switch (Resolve(delivery))
            {
                case Failure<IRoute, Error>(var unknown):
                    MessagingLogMessages.UnknownMessageType(
                        Logger, delivery.MessageId, delivery.Source, (unknown as UnknownMessageTypeError)?.TypeName, delivery.DeliveryAttempt);
                    return Task.FromResult(Result.Failure<Unit, Error>(unknown));

                case Success<IRoute, Error>(var route):
                    // The tag value comes from the registered names only: an unknown name from the wire would be unbounded.
                    Activity.Current?.SetTag(MessagingTelemetry.MessageTypeTag, Services.Types.NameOf(route.MessageType));
                    return route.HandleAsync(new RouteCall(delivery, context, Services.Scopes, Services.Serializer, Options.Resilience, Logger, abort));

                default:
                    throw new InvalidOperationException();
            }
        });

    private Result<IRoute, Error> Resolve(Delivery delivery)
    {
        if (delivery.Type is null)
            return _routes.Count == 1
                ? Result.Success<IRoute, Error>(_routes.Values.Single())
                : Result.Failure<IRoute, Error>(MessageTypeMap.Unknown(null, "The message names no type and the consumer handles several."));

        return Services.Types.TypeOf(delivery.Type) is { } type && _routes.TryGetValue(type, out var route)
            ? Result.Success<IRoute, Error>(route)
            : Result.Failure<IRoute, Error>(MessageTypeMap.Unknown(delivery.Type, "The consumer has no handler for the message type."));
    }
}

/// <summary>Handles requests and sends the answer, or the failure, to the reply address of each.</summary>
internal sealed class RequestConsumerHost<TRequest, TResponse>(ConsumerServices services, ConsumerOptions options)
    : ConsumerHost(services, options)
{
    protected override Task<Disposition> ProcessAsync(Delivery delivery, DeliveryRuntime runtime, CancellationToken abort) =>
        runtime.ProcessAsync(
            delivery,
            abort,
            context => HandleAsync(delivery, context, abort),

            // The caller is waiting: say so instead of letting it run into its timeout.
            (failed, error) => failed.ReplyTo is null
                ? Task.FromResult(Result.Success<Unit, Error>(Unit.Value))
                : TellRequesterAsync(failed, error, abort));

    // How long the failure reply of a dead-lettered request may take. The requester may have gone away, and that must cost one failed
    // send, never a delivery that hangs.
    private static readonly TimeSpan FailureReplyTimeout = TimeSpan.FromSeconds(30);

    private async Task<Result<Unit, Error>> TellRequesterAsync(Delivery failed, Error error, CancellationToken abort)
    {
        using var timeout = new CancellationTokenSource(FailureReplyTimeout, Services.Time);
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(abort, timeout.Token);
        return await ReplyAsync(failed, Result.Failure<TResponse, Error>(error), bounded.Token);
    }

    private async Task<Result<Unit, Error>> HandleAsync(Delivery delivery, MessageContext context, CancellationToken abort)
    {
        if (delivery.ReplyTo is null)
            return Result.Failure<Unit, Error>(new BadRequestError { Message = "A request must carry a reply address.", Code = "NO_REPLY_TO" });

        if (Services.Types.Mismatch(delivery, typeof(TRequest)) is { } unknown)
        {
            MessagingLogMessages.UnknownMessageType(Logger, delivery.MessageId, delivery.Source, unknown.TypeName, delivery.DeliveryAttempt);
            return Result.Failure<Unit, Error>(unknown);
        }

        return await Services.Serializer.Deserialize<TRequest>(delivery.Body).BindAsync(async request =>
        {
            await using var scope = Services.Scopes.CreateAsyncScope();
            var handler = scope.ServiceProvider.GetRequiredService<IRequestHandler<TRequest, TResponse>>();
            var response = await Guarded.RunAsync(
                Options.Resilience,
                ct => handler.HandleAsync(request, context, ct),
                abort,
                exception => MessagingLogMessages.HandlerThrew(Logger, exception, context.MessageId, context.Source, exception.GetType().Name));

            return response switch
            {
                // Not an answer: let the runtime retry it. The caller keeps waiting.
                Failure<TResponse, Error>(var error) when !Dispositions.IsReply(error) => Result.Failure<Unit, Error>(error),
                _ => await ReplyAsync(delivery, response, abort),
            };
        });
    }

    private async Task<Result<Unit, Error>> ReplyAsync(Delivery request, Result<TResponse, Error> response, CancellationToken cancellationToken)
    {
        var serializer = Services.Serializer;
        var reply = response switch
        {
            Success<TResponse, Error>(var value) => serializer.Serialize(value).Map(body => (Status: "ok", Body: body)),
            Failure<TResponse, Error>(var error) => serializer.Serialize<Error>(error.ForTheWire()).Map(body => (Status: "error", Body: body)),
        };

        return await reply.BindAsync(prepared => TransportCalls.SendAsync(
            Transport,
            new OutboundMessage
            {
                Destination = request.ReplyTo!.Destination,
                OrderingKey = request.ReplyTo.Session,
                MessageId = Guid.NewGuid().ToString("N"),
                CorrelationId = request.CorrelationId,
                ContentType = serializer.ContentType,
                Body = prepared.Body,
                Headers = new Dictionary<string, string>(MessagingTelemetry.Inject(Activity.Current)) { [MessagingHeaders.ReplyStatus] = prepared.Status },
            },
            cancellationToken));
    }
}
