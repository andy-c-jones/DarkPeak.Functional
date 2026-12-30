using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DarkPeak.Functional.Messaging.AspNet;

/// <summary>Metadata on every operations endpoint, so the startup check can find them.</summary>
public sealed record MessagingOperationsEndpoint;

/// <summary>A consumer as the operations endpoints show it.</summary>
/// <param name="Name">The consumer's name.</param>
/// <param name="Queue">The queue, topic or subscription it reads.</param>
/// <param name="State">Its state: <c>Running</c>, <c>Paused</c>, <c>Recovering</c>, <c>Faulted</c> or <c>Stopped</c>.</param>
/// <param name="PausedManually">Whether an operator (or stop-the-line) paused it.</param>
/// <param name="PausedByCircuitUntil">Until when an open circuit pauses it, if one does.</param>
/// <param name="LastErrorType">The type name of the last transport error, never its message.</param>
public sealed record ConsumerDto(
    string Name, string Queue, string State, bool PausedManually, DateTimeOffset? PausedByCircuitUntil, string? LastErrorType);

/// <summary>A dead letter as the operations endpoints show it. The body and the headers are never included: they may hold personal data.</summary>
/// <param name="MessageId">The logical message id.</param>
/// <param name="Type">The wire name of the message type, when it has one.</param>
/// <param name="DeliveryAttempt">How many times it was delivered before it was dead-lettered.</param>
/// <param name="Reason">Why it was dead-lettered.</param>
/// <param name="ErrorType">The type name of the failure that caused it.</param>
/// <param name="ErrorMessage">The failure's message, cut to 200 characters by the transport.</param>
/// <param name="DeadLetteredAt">When it was dead-lettered, when the broker says.</param>
/// <param name="BodyBytes">The size of the body.</param>
public sealed record DeadLetterDto(
    string MessageId, string? Type, int DeliveryAttempt, string Reason, string? ErrorType, string? ErrorMessage, DateTimeOffset? DeadLetteredAt, int BodyBytes);

/// <summary>What to replay: all fields are optional and narrow the selection.</summary>
/// <param name="Max">The most dead letters to look at, 100 by default and at most 1000.</param>
/// <param name="DryRun">Report what would be replayed without changing anything.</param>
/// <param name="Type">Replay only messages with this wire type name.</param>
/// <param name="Reason">Replay only messages dead-lettered for this reason.</param>
public sealed record ReplayRequest(int? Max = null, bool DryRun = false, string? Type = null, string? Reason = null);

internal sealed class OperationsOptions(string policy)
{
    public string Policy { get; } = policy;

    // Set by MapMessagingOperations: the endpoint data sources are not in the container with minimal hosting.
    public IEndpointRouteBuilder? Routes { get; set; }
}

/// <summary>
/// Operations endpoints for consumers and dead letters. They are protected by default and cannot be made anonymous: there is no
/// overload without an authorization policy, and the host refuses to start when the policy is missing, when an endpoint allows anonymous
/// access or when the endpoints were never mapped.
/// </summary>
public static class MessagingOperationsExtensions
{
    private const int DefaultMax = 100;
    private const int HardMax = 1000;

    /// <summary>
    /// Registers the operations endpoints' startup check. Call <see cref="MapMessagingOperations"/> after building the application.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="authorizationPolicy">The authorization policy every endpoint requires. Define it with <c>AddAuthorization</c>.</param>
    /// <returns>The service collection, for chaining.</returns>
    public static IServiceCollection AddMessagingOperations(this IServiceCollection services, string authorizationPolicy)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(authorizationPolicy);
        services.AddSingleton(new OperationsOptions(authorizationPolicy));
        services.AddSingleton<IHostedService, OperationsStartupCheck>();
        return services;
    }

    /// <summary>
    /// Maps <c>GET /consumers</c>, <c>GET /consumers/{name}</c>, <c>POST /consumers/{name}/pause</c>, <c>POST /consumers/{name}/resume</c>,
    /// <c>GET /consumers/{name}/dead-letters</c> and <c>POST /consumers/{name}/dead-letters/replay</c> under <paramref name="prefix"/>. Dead letters
    /// are reached through a consumer, so only the queues of registered consumers can be touched. The dead-letter endpoints need a transport
    /// (every one of them has the capability) and <c>AddDeadLetterReplay()</c> for the replay.
    /// </summary>
    /// <param name="endpoints">The endpoint route builder, usually the <c>WebApplication</c>.</param>
    /// <param name="prefix">The route prefix, <c>/messaging</c> by default.</param>
    /// <returns>The route group, to add more endpoint conventions such as rate limiting. Do not add <c>AllowAnonymous</c>: the host will not start.</returns>
    public static RouteGroupBuilder MapMessagingOperations(this IEndpointRouteBuilder endpoints, string prefix = "/messaging")
    {
        var options = endpoints.ServiceProvider.GetService<OperationsOptions>()
            ?? throw new InvalidOperationException("Call services.AddMessagingOperations(policy) before MapMessagingOperations.");

        options.Routes = endpoints;
        var group = endpoints.MapGroup(prefix)
            .RequireAuthorization(options.Policy)
            .WithMetadata(new MessagingOperationsEndpoint())
            .AddEndpointFilter(RefuseAnonymous);

        group.MapGet("/consumers", (IConsumerControl control) =>
            control.Consumers.Order().Select(name => control.Status(name) is Success<ConsumerStatus, Error>(var status) ? Describe(name, status) : null).OfType<ConsumerDto>());

        group.MapGet("/consumers/{name}", (string name, IConsumerControl control) => Reply(name, control.Status(name)));

        group.MapPost("/consumers/{name}/pause", async (string name, IConsumerControl control, CancellationToken cancellationToken) =>
            await control.PauseAsync(name, cancellationToken) is Failure<Unit, Error>(var error) ? Failed(error) : Reply(name, control.Status(name)));

        group.MapPost("/consumers/{name}/resume", async (string name, IConsumerControl control, CancellationToken cancellationToken) =>
            await control.ResumeAsync(name, cancellationToken) is Failure<Unit, Error>(var error) ? Failed(error) : Reply(name, control.Status(name)));

        group.MapGet("/consumers/{name}/dead-letters", async (string name, int? max, IConsumerControl control, IDeadLetterTransport dead, CancellationToken cancellationToken) =>
        {
            if (control.Status(name) is not Success<ConsumerStatus, Error>(var status))
                return Results.NotFound();

            return await dead.PeekDeadLettersAsync(status.Queue, Clamp(max), cancellationToken) switch
            {
                Success<IReadOnlyList<DeadLetteredMessage>, Error>(var messages) => Results.Ok(messages.Select(Describe)),
                Failure<IReadOnlyList<DeadLetteredMessage>, Error>(var error) => Failed(error),
            };
        });

        group.MapPost("/consumers/{name}/dead-letters/replay", async (
            string name, ReplayRequest? request, IConsumerControl control, IDeadLetterReplayer replayer, CancellationToken cancellationToken) =>
        {
            if (control.Status(name) is not Success<ConsumerStatus, Error>(var status))
                return Results.NotFound();

            request ??= new ReplayRequest();
            var replayed = await replayer.ReplayAsync(
                status.Queue,
                new ReplayOptions { MaxMessages = Clamp(request.Max), DryRun = request.DryRun, Filter = FilterOf(request) },
                cancellationToken);

            return replayed switch
            {
                Success<ReplayReport, Error>(var report) => Results.Ok(report),
                Failure<ReplayReport, Error>(var error) => Failed(error),
            };
        });

        return group;
    }

    private static int Clamp(int? max) => Math.Clamp(max ?? DefaultMax, 1, HardMax);

    private static Func<DeadLetteredMessage, bool>? FilterOf(ReplayRequest request) =>
        request is { Type: null, Reason: null }
            ? null
            : message => (request.Type is null || message.Delivery.Type == request.Type) && (request.Reason is null || message.Reason == request.Reason);

    private static ConsumerDto Describe(string name, ConsumerStatus status) =>
        new(name, status.Queue, status.State.ToString(), status.PausedManually, status.PausedByCircuitUntil, status.LastError?.GetType().Name);

    private static DeadLetterDto Describe(DeadLetteredMessage message) =>
        new(
            message.Delivery.MessageId,
            message.Delivery.Type,
            message.Delivery.DeliveryAttempt,
            message.Reason,
            message.ErrorType,
            message.ErrorMessage,
            message.DeadLetteredAt,
            message.Delivery.Body.Length);

    private static IResult Reply(string name, Result<ConsumerStatus, Error> status) =>
        status is Success<ConsumerStatus, Error>(var value) ? Results.Ok(Describe(name, value)) : Results.NotFound();

    // A failure is reported by status only: an error message can carry a connection string or a queue address.
    private static IResult Failed(Error error) => error switch
    {
        NotFoundError => Results.NotFound(),
        ValidationError or BadRequestError => Results.Problem(statusCode: StatusCodes.Status400BadRequest),
        _ => Results.Problem(statusCode: StatusCodes.Status500InternalServerError),
    };

    // Belt and braces for the startup check: an endpoint that was made anonymous after mapping still refuses to run.
    private static async ValueTask<object?> RefuseAnonymous(EndpointFilterInvocationContext context, EndpointFilterDelegate next) =>
        context.HttpContext.GetEndpoint()?.Metadata.GetMetadata<IAllowAnonymous>() is not null
            ? Results.Problem("Messaging operations endpoints cannot be anonymous.", statusCode: StatusCodes.Status500InternalServerError)
            : await next(context);
}

internal sealed class OperationsStartupCheck(IServiceProvider services, OperationsOptions options) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var policies = services.GetService<IAuthorizationPolicyProvider>()
            ?? throw new InvalidOperationException("The messaging operations endpoints need authorization: call services.AddAuthorization and define the policy.");

        if (await policies.GetPolicyAsync(options.Policy) is null)
            throw new InvalidOperationException($"The authorization policy '{options.Policy}' for the messaging operations endpoints is not defined: add it with AddAuthorization.");

        var ours = (options.Routes?.DataSources ?? [])
            .SelectMany(source => source.Endpoints)
            .Where(endpoint => endpoint.Metadata.GetMetadata<MessagingOperationsEndpoint>() is not null)
            .ToList();
        if (ours.Count == 0)
            throw new InvalidOperationException("AddMessagingOperations was called but MapMessagingOperations was not.");

        foreach (var endpoint in ours)
        {
            if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
                throw new InvalidOperationException($"{endpoint.DisplayName} is anonymous. Messaging operations must always be protected.");

            if (!endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>().Any(data => data.Policy == options.Policy))
                throw new InvalidOperationException($"{endpoint.DisplayName} does not require the '{options.Policy}' policy.");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
