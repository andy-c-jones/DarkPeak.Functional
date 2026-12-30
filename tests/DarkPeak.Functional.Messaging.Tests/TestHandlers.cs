namespace DarkPeak.Functional.Messaging.Tests;

/// <summary>What a scripted handler does with a message; swap it per test.</summary>
/// <typeparam name="TMessage">The message type.</typeparam>
public sealed class Script<TMessage>
{
    public Func<TMessage, MessageContext, CancellationToken, Task<Result<Unit, Error>>> Handle { get; set; } =
        static (_, _, _) => Task.FromResult(Ok);

    public static Result<Unit, Error> Ok { get; } = Result.Success<Unit, Error>(Unit.Value);

    public static Result<Unit, Error> Fail(Error error) => Result.Failure<Unit, Error>(error);
}

/// <summary>A scoped handler that records each delivery and then runs the test's script, so the registration is the real one.</summary>
public sealed class ScriptedHandler<TMessage>(Script<TMessage> script, Recorder recorder) : IMessageHandler<TMessage>
{
    public Task<Result<Unit, Error>> HandleAsync(TMessage message, MessageContext context, CancellationToken cancellationToken)
    {
        recorder.Add($"{Describe(message)}#{context.DeliveryAttempt}");
        return script.Handle(message, context, cancellationToken);
    }

    internal static string Describe(TMessage message) => message switch
    {
        OrderPlaced order => order.Id,
        OrderCancelled order => order.Id,
        OrderShipped order => order.Id,
        OrderPaid order => order.Id,
        _ => message?.ToString() ?? "",
    };
}

/// <summary>A scoped batch handler that records each batch as <c>[a,b]</c> and runs the test's script on it.</summary>
public sealed class Batches
{
    /// <summary>Gets or sets a value indicating whether the recorded batch lists its items sorted, for consumers whose items arrive in no set order.</summary>
    public bool Sorted { get; set; }

    public Func<IReadOnlyList<BatchItem<OrderPlaced>>, IReadOnlyList<Result<Unit, Error>>> Handle { get; set; } =
        static batch => [.. batch.Select(_ => Script<OrderPlaced>.Ok)];
}

public sealed class ScriptedBatchHandler(Batches batches, Recorder recorder) : IBatchMessageHandler<OrderPlaced>
{
    public Task<IReadOnlyList<Result<Unit, Error>>> HandleAsync(IReadOnlyList<BatchItem<OrderPlaced>> batch, CancellationToken cancellationToken)
    {
        var items = batch.Select(item => $"{item.Message.Id}#{item.Context.DeliveryAttempt}");
        recorder.Add("[" + string.Join(",", batches.Sorted ? items.Order() : items) + "]");
        return Task.FromResult(batches.Handle(batch));
    }
}

/// <summary>Answers price queries; the script decides.</summary>
public sealed class PriceService
{
    public Func<PriceQuery, Result<Price, Error>> Answer { get; set; } =
        static query => Result.Success<Price, Error>(new Price(query.Sku, 9.99m));
}

public sealed class PriceHandler(PriceService service, Recorder recorder) : IRequestHandler<PriceQuery, Price>
{
    public Task<Result<Price, Error>> HandleAsync(PriceQuery request, MessageContext context, CancellationToken cancellationToken)
    {
        recorder.Add($"{request.Sku}#{context.DeliveryAttempt}");
        return Task.FromResult(service.Answer(request));
    }
}
