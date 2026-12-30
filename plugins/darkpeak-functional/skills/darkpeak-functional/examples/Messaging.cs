using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;
using DarkPeak.Functional.Messaging;
using DarkPeak.Functional.Messaging.InMemory;
using Microsoft.Extensions.DependencyInjection;

namespace Examples.Messaging;

// Every message type that crosses a queue has a stable wire name. There is no fallback to the CLR type name.
[MessageType("order.placed")]
public sealed record OrderPlaced(string OrderId, string Customer, decimal Total);

[MessageType("order.cancelled")]
public sealed record OrderCancelled(string OrderId);

public sealed record PriceQuery(string Sku);

public sealed record Price(string Sku, decimal Amount);

public interface IBilling
{
    Task<Result<Unit, Error>> ChargeAsync(OrderPlaced order, CancellationToken cancellationToken);
}

public interface IPriceList
{
    Task<Option<Price>> FindAsync(string sku, CancellationToken cancellationToken);
}

// The Result is the whole outcome. Success acknowledges the message; a failure is classified by its error type:
// validation and bad-request errors dead-letter at once, everything else is retried up to MaxDeliveryAttempts.
// The handler never touches the broker.
public sealed class OrderPlacedHandler(IBilling billing) : IMessageHandler<OrderPlaced>
{
    public Task<Result<Unit, Error>> HandleAsync(OrderPlaced message, MessageContext context, CancellationToken cancellationToken) =>
        message.Total <= 0
            ? Task.FromResult(Result.Failure<Unit, Error>(new ValidationError { Message = "The total must be positive." }))
            : billing.ChargeAsync(message, cancellationToken);
}

public sealed class OrderCancelledHandler : IMessageHandler<OrderCancelled>
{
    public Task<Result<Unit, Error>> HandleAsync(OrderCancelled message, MessageContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Result.Success<Unit, Error>(Unit.Value));
}

public static class Classification
{
    // "Come back in 30 seconds": a transient failure that carries the delay.
    public static Error GatewayBusy(Error cause) => cause.AsTransient(TimeSpan.FromSeconds(30));

    // A declined card is declined again: dead-letter at once, however many attempts are left.
    public static Error CardDeclined() => new ConflictError { Message = "The card was declined." }.AsPermanent();

    // The same answers the runtime uses, for your own code and tests.
    public static (bool Permanent, TimeSpan? RetryAfter) Describe(Error error) =>
        (MessagingErrors.IsPermanent(error), MessagingErrors.RetryAfterOf(error));
}

public sealed class OrderPublisher(IMessagePublisher publisher)
{
    // Messages with the same ordering key are handled in publish order by an ordered consumer.
    public Task<Result<Unit, Error>> PlacedAsync(OrderPlaced order, CancellationToken cancellationToken) =>
        publisher.PublishAsync(
            order,
            new PublishOptions { MessageId = order.OrderId, OrderingKey = order.Customer },
            cancellationToken);
}

public sealed class OrderImportHandler : IBatchMessageHandler<OrderPlaced>
{
    // One result per item, in order. A failed item is settled on its own; the others are acknowledged.
    public Task<IReadOnlyList<Result<Unit, Error>>> HandleAsync(
        IReadOnlyList<BatchItem<OrderPlaced>> batch, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Result<Unit, Error>>>(
        [
            .. batch.Select(item => item.Message.Total > 0
                ? Result.Success<Unit, Error>(Unit.Value)
                : Result.Failure<Unit, Error>(new ValidationError { Message = "The total must be positive." })),
        ]);
}

public sealed class PriceHandler(IPriceList prices) : IRequestHandler<PriceQuery, Price>
{
    // A final answer such as "not found" is sent back as the reply. TransientError, RateLimitError, CircuitBreakerOpenError and InternalError are retried while the caller waits.
    public async Task<Result<Price, Error>> HandleAsync(PriceQuery request, MessageContext context, CancellationToken cancellationToken)
    {
        var found = await prices.FindAsync(request.Sku, cancellationToken);
        return found.ToResult<Price, Error>(new NotFoundError
        {
            Message = $"No price for {request.Sku}.",
            ResourceType = "Price",
            ResourceId = request.Sku,
        });
    }
}

public sealed class PriceClient(IMessageRequester requester)
{
    public Task<Result<Price, Error>> PriceOfAsync(string sku, CancellationToken cancellationToken) =>
        requester.RequestAsync<PriceQuery, Price>(
            new PriceQuery(sku),
            new RequestOptions { Timeout = TimeSpan.FromSeconds(5) },
            cancellationToken);
}

public sealed class DeadLetterTools(IDeadLetterReplayer replayer, IConsumerControl control)
{
    // Look first (DryRun), then replay what the filter accepts. A replay publishes first and removes second,
    // so a crash in between duplicates a message and never loses one: keep consumers idempotent.
    public Task<Result<ReplayReport, Error>> DryRunAsync(CancellationToken cancellationToken) =>
        replayer.ReplayAsync("orders", new ReplayOptions { DryRun = true, MaxMessages = 50 }, cancellationToken);

    public Task<Result<ReplayReport, Error>> ReplayPlacedAsync(CancellationToken cancellationToken) =>
        replayer.ReplayAsync(
            "orders",
            new ReplayOptions { Filter = letter => letter.Delivery.Type == "order.placed", MaxMessages = 50 },
            cancellationToken);

    public Task<Result<Unit, Error>> StopTheLineAsync(CancellationToken cancellationToken) =>
        control.PauseAsync("orders", cancellationToken);

    public Task<Result<Unit, Error>> ResumeAsync(CancellationToken cancellationToken) =>
        control.ResumeAsync("orders", cancellationToken);
}

public static class MessagingRegistration
{
    // The policy wraps each handler call. It is a ResiliencePolicy<Error>, because a handler can fail with any Error.
    // IsRetryableInProcess keeps permanent failures, and failures that asked for a later retry, out of the in-process retry.
    public static ResiliencePolicy<Error> BillingPolicy() =>
        ResiliencePolicy.Create<Error>()
            .WithTimeout(TimeSpan.FromSeconds(10))
            .WithRetry(retry => retry
                .WithMaxAttempts(3)
                .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(200)))
                .WithRetryWhen(MessagingErrors.IsRetryableInProcess))
            .WithCircuitBreaker(breaker => breaker
                .WithFailureThreshold(5)
                .WithResetTimeout(TimeSpan.FromSeconds(30)))
            .Build();

    // UseInMemory() is the transport for tests. Replace it with the provider's Use... call (see the providers reference).
    // An open circuit pauses the consumer until the circuit may close, so messages wait on the broker.
    public static IServiceCollection AddOrderMessaging(this IServiceCollection services) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with
            {
                Queue = "orders",
                MaxConcurrency = 8,
                MaxDeliveryAttempts = 5,
                Resilience = BillingPolicy(),
            }));

    // Several message types on one queue: each needs a wire name, and a type with no handler is retried, then dead-lettered.
    public static IServiceCollection AddOrderEvents(this IServiceCollection services) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .MapPublisher<OrderPlaced>("orders")
            .MapPublisher<OrderCancelled>("orders")
            .AddConsumer(
                options => options with { Queue = "orders", Name = "order-events" },
                routes => routes
                    .Handle<OrderPlaced, OrderPlacedHandler>()
                    .Handle<OrderCancelled, OrderCancelledHandler>()));

    // Ordered: one message per ordering key at a time, in publish order. A failure is retried in place so nothing overtakes it.
    // PauseOnDeadLetter stops the line, so a person looks at the cause before more messages are taken.
    public static IServiceCollection AddOrderedOrders(this IServiceCollection services) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .MapPublisher<OrderPlaced>("orders")
            .AddConsumer<OrderPlaced, OrderPlacedHandler>(options => options with
            {
                Queue = "orders",
                Ordered = true,
                PauseOnDeadLetter = true,
            }));

    public static IServiceCollection AddOrderImport(this IServiceCollection services) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .AddBatchConsumer<OrderPlaced, OrderImportHandler>(options => options with
            {
                Queue = "orders",
                MaxBatchSize = 50,
                MaxBatchWait = TimeSpan.FromMilliseconds(500),
            }));

    public static IServiceCollection AddPricing(this IServiceCollection services) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .MapPublisher<PriceQuery>("prices")
            .AddRequester()
            .AddRequestHandler<PriceQuery, Price, PriceHandler>(options => options with { Queue = "prices" }));

    public static IServiceCollection AddDeadLetterTools(this IServiceCollection services) =>
        services.AddDarkPeakMessaging(messaging => messaging
            .UseInMemory()
            .AddDeadLetterReplay());
}

public static class MessagingTests
{
    // Tests resolve the consumers through a real container: ValidateOnBuild and ValidateScopes make a missing
    // transport, handler or lifetime mistake fail here, not when the first message arrives.
    public static ServiceProvider BuildForTests(IBilling billing)
    {
        var services = new ServiceCollection();
        services.AddSingleton(billing);
        services.AddOrderMessaging();
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }
}
