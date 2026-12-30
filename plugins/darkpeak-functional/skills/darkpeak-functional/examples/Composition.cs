using System.Collections.Immutable;
using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;

namespace Examples.Composition;

public sealed record Profile(int UserId, string Name);

public sealed record Order(int Id, decimal Total, bool Paid);

public sealed record Dashboard(Profile Profile, ImmutableArray<Order> Orders);

public static class Collections
{
    // Traverse maps and sequences in one pass; Sequence flips a collection of monads inside out.
    public static Option<IEnumerable<int>> ParseAll(IEnumerable<string> texts) =>
        texts.Traverse(text => Option.TryParse<int>(text));

    public static Result<IEnumerable<Profile>, Error> LoadAll(
        IEnumerable<int> ids,
        Func<int, Result<Profile, Error>> load) =>
        ids.Traverse(load);

    public static Validation<IEnumerable<string>, ValidationError> ValidateAll(
        IEnumerable<string> names,
        Func<string, Validation<string, ValidationError>> validate) =>
        names.Traverse(validate);

    public static IEnumerable<string> PresentNames(IEnumerable<Option<string>> names) => names.Choose();

    public static (IEnumerable<Order> Succeeded, IEnumerable<Error> Failed) SplitOutcomes(
        IEnumerable<Result<Order, Error>> outcomes) =>
        outcomes.Partition();
}

public static class Concurrency
{
    // Join runs independent tasks together and keeps railway semantics: the first failure to arrive wins at once.
    public static Task<Result<Dashboard, Error>> LoadDashboardAsync(
        int userId,
        Func<int, Task<Result<Profile, Error>>> fetchProfile,
        Func<int, Task<Result<ImmutableArray<Order>, Error>>> fetchOrders) =>
        fetchProfile(userId)
            .Join(fetchOrders(userId))
            .Map(pair => new Dashboard(pair.Item1, pair.Item2));

    public static Task<Result<IEnumerable<Profile>, Error>> LoadAllAsync(
        IEnumerable<int> ids,
        Func<int, Task<Result<Profile, Error>>> fetchProfile) =>
        ids.TraverseParallel(fetchProfile);

    // Dependent steps chain on the task without intermediate awaits; BindAsync takes a Task-returning step.
    public static Task<string> ReceiptAsync(
        int userId,
        Func<int, Task<Result<Profile, Error>>> fetchProfile,
        Func<Profile, Task<Result<Order, Error>>> placeOrder) =>
        fetchProfile(userId)
            .BindAsync(placeOrder)
            .Map(order => $"Order {order.Id}: {order.Total:C}")
            .Match(
                success: receipt => receipt,
                failure: error => $"Failed: {error.Message}");
}

public static class Pipelines
{
    static Result<int, Error> Parse(string input) =>
        int.TryParse(input, out var number)
            ? number
            : new ValidationError { Message = "Not a number" };

    static Result<int, Error> Positive(int number) =>
        number > 0
            ? number
            : new ValidationError { Message = "Must be positive" };

    // A reusable railway: each step takes the previous output and stops at the first failure.
    public static Func<string, Result<string, Error>> Describe { get; } =
        Pipeline.Create<string, Error>()
            .Then(input => Parse(input))
            .Then(number => Positive(number))
            .Then(number => $"Value: {number}")
            .Build();

    public static string Normalize(string text) =>
        text.Pipe(value => value.Trim()).Pipe(value => value.ToUpperInvariant());
}

// An observer sees every step that runs, with its name, index and outcome. Keep it fast: it runs on the step's thread.
public sealed class StepTimer(Action<string, TimeSpan, Error?> record) : IPipelineObserver
{
    public void StepStarting(PipelineStep step)
    {
    }

    public void StepCompleted(PipelineStep step, TimeSpan elapsed, Error? error) =>
        record($"{step.PipelineName}/{step.StepName}", elapsed, error);
}

public static class NamedPipelines
{
    static Result<int, Error> Parse(string input) =>
        int.TryParse(input, out var number)
            ? number
            : new ValidationError { Message = "Not a number" };

    // Names are optional and fixed: they label logs, spans and metrics. Unnamed steps are called step_1, step_2 and so on.
    public static Func<string, Result<int, Error>> Counted(Action<string, TimeSpan, Error?> record) =>
        Pipeline.Create<string, Error>("count")
            .Then("parse", input => Parse(input))
            .Then("double", number => number * 2)
            .Observe(new StepTimer(record))
            .Build();
}

public sealed record SignUp(string Name, int Age);

public sealed record Member(string Name, int Age);

public static class ValidationPipelines
{
    static Validation<string, ValidationError> Name(string name) =>
        string.IsNullOrWhiteSpace(name)
            ? Validation.Invalid<string, ValidationError>(new ValidationError { Message = "Name is required" })
            : Validation.Valid<string, ValidationError>(name.Trim());

    static Validation<int, ValidationError> Age(int age) =>
        age is >= 0 and <= 150
            ? Validation.Valid<int, ValidationError>(age)
            : Validation.Invalid<int, ValidationError>(new ValidationError { Message = "Age must be 0-150" });

    // Every step sees the original input and all errors accumulate.
    public static Func<SignUp, Validation<Member, ValidationError>> Validate { get; } =
        ValidationPipeline.Create<SignUp, ValidationError>()
            .Validate(form => Name(form.Name))
            .Validate(form => Age(form.Age))
            .Build((name, age) => new Member(name, age));
}

public static class Streams
{
    public static IAsyncEnumerable<Order> PaidOrders(IAsyncEnumerable<Result<Order, Error>> outcomes) =>
        outcomes.ChooseResults().Where(order => order.Paid);

    public static IAsyncEnumerable<decimal> Enriched(
        IAsyncEnumerable<Order> orders,
        Func<Order, Task<decimal>> fetchTax) =>
        orders.MapAsync(async order => order.Total + await fetchTax(order));

    public static IAsyncEnumerable<IReadOnlyList<Order>> InBatches(IAsyncEnumerable<Order> orders) =>
        orders.Buffer(100);
}
