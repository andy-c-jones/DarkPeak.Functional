# Composing many values: Sequence, Traverse, Join, pipelines, async streams

Use when: you have a collection of `Option`/`Result`/`Validation` values, several independent async calls, a multi-step workflow, or an `IAsyncEnumerable`. Replace hand-written loops, `Task.WhenAll` plumbing and error lists with these operators. Namespaces: `DarkPeak.Functional` (`Pipeline`, `ValidationPipeline`, `Pipe`, `Compose`) and `DarkPeak.Functional.Extensions` (everything else here). Examples: `examples/Composition.cs`.

| Need | API | Semantics |
|---|---|---|
| `IEnumerable<Result<T,E>>` to `Result<IEnumerable<T>,E>` | `Sequence` | Fail-fast: first failure |
| Map then sequence in one pass | `Traverse(f)` | Option: any `None` gives `None`. Result: first failure. Validation: accumulates every error |
| Keep only the successes or present values | `Choose` (Option, Result), `ChooseMap`, `ChooseValid` (streams) | Drops `None`/`Failure` |
| Split successes and failures | `Partition` (Result: `(Successes, Failures)`, Either: `(Lefts, Rights)`) | Sync |
| Collect every error of `Result<T, ValidationError>` values | `CollectErrors()` | Success with all values, or one aggregated `ValidationError`. Prefer `Validation` + `Traverse` for new code |
| Combine 2 to 8 independent values into a tuple | `Join` on Option, Result, Validation | Option and Result fail-fast, Validation accumulates |
| Combine independent `Task<...>` values | `Join` on `Task<Result>`, `Task<Option>`, `Task<Validation>` | Concurrent. Result and Option fail fast; Validation waits for every task. The next step receives a tuple |
| Combine validations with a projection | `ZipWith` (2 to 8), `ZipWithAsync` | Accumulates; `Apply` is the curried form |
| Collections of tasks or async functions | `SequenceAsync`, `TraverseAsync` (sequential), `SequenceParallel`, `TraverseParallel` (concurrent) for Option, Result and Validation; `PartitionAsync`, `PartitionParallel`, `ChooseAsync`, `ChooseParallel` for Result | Sequence and Traverse fail fast for Result and Option. Validation, Partition and Choose need every result |
| Chain steps on a task without awaiting | `Map`, `MapAsync`, `Bind`, `BindAsync`, `Tap`, `Match`, `MatchAsync`, `OrElse`, `GetValueOrDefault`, `GetValueOrThrow` on `Task<Result>`; `Task<Option>` and `Task<Validation>` have the matching operations (plus `TapError`, `MapError` for Result) | `Bind` takes a sync step, `BindAsync` a `Task`-returning step |
| Pipe a value through functions | `Pipe`, `PipeAsync`, `Compose`, `ComposeAsync` | Sequential, ad hoc |
| Reusable fail-fast workflow | `Pipeline.Create<TInput, TError>()` then `Then`, `ThenAsync`, `Build` | Each step takes the previous output; once you call `ThenAsync` the pipeline stays async |
| Name a pipeline and its steps | `Pipeline.Create<TInput, TError>("name")`, `Then("step", ...)`, `ThenAsync("step", ...)` | Unnamed steps are `step_1`, `step_2`. Names label logs, spans and the step-duration metric, so keep them fixed. The builders resolve names at `Build()`, so call order does not matter |
| Watch the steps | `Observe(IPipelineObserver)` (`StepStarting(PipelineStep)`, `StepCompleted(PipelineStep, elapsed, Error?)`) | Observers are additive. Only steps that run are reported: after a failure the later steps are skipped. A step that throws propagates unchanged and is not reported. For logging use `WithLogging` from [observability](observability.md) |
| Reusable accumulating validation | `ValidationPipeline.Create<TInput, TError>()` then `Validate`, `ValidateAsync`, `Build(combiner)` | Every step sees the original input; up to 8 steps; async steps run concurrently; `Build` of a pipeline returns a function you can use as a step of another |

## Collections

```csharp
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
```

## Independent async work

```csharp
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
```

## Reusable workflows

```csharp
    public static Func<string, Result<string, Error>> Describe { get; } =
        Pipeline.Create<string, Error>()
            .Then(input => Parse(input))
            .Then(number => Positive(number))
            .Then(number => $"Value: {number}")
            .Build();
```

```csharp
public sealed class StepTimer(Action<string, TimeSpan, Error?> record) : IPipelineObserver
{
    public void StepStarting(PipelineStep step)
    {
    }

    public void StepCompleted(PipelineStep step, TimeSpan elapsed, Error? error) =>
        record($"{step.PipelineName}/{step.StepName}", elapsed, error);
}
```

```csharp
    // Names are optional and fixed: they label logs, spans and metrics. Unnamed steps are called step_1, step_2 and so on.
    public static Func<string, Result<int, Error>> Counted(Action<string, TimeSpan, Error?> record) =>
        Pipeline.Create<string, Error>("count")
            .Then("parse", input => Parse(input))
            .Then("double", number => number * 2)
            .Observe(new StepTimer(record))
            .Build();
```

```csharp
    public static Func<SignUp, Validation<Member, ValidationError>> Validate { get; } =
        ValidationPipeline.Create<SignUp, ValidationError>()
            .Validate(form => Name(form.Name))
            .Validate(form => Age(form.Age))
            .Build((name, age) => new Member(name, age));
```

## Async streams (`IAsyncEnumerable<T>`)

For synchronous delegates use the BCL async LINQ (`Select`, `Where`, `SelectMany`); the `Map`/`Filter`/`Bind` aliases were removed in 2.0. The library adds `MapAsync`, `FilterAsync`, `BindAsync` (Task delegates), `Tap`, `TapAsync`, `Scan`, `ScanAsync`, `Unfold`, `UnfoldAsync`, `Buffer` (yields `IReadOnlyList<T>`), `ForEachAsync`, plus stream operators for monads: `MapOption`, `BindOption`, `FirstOrNoneAsync`, `SingleOrNoneAsync`, `LastOrNoneAsync`, `MapResult`, `BindResult`, `TapResult`, `TapResultError`, `ChooseResults`, `MapValid`, `TapValid`, `ChooseValid`, and conversions `ToOptionStream`, `ToResultStream`, `ToEitherStream`, `ToValidationStream`.

```csharp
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
```

## Do not hand-roll

- A `foreach` that collects values and errors into two lists: use `Sequence`, `Traverse`, `Partition` or a `ValidationPipeline`.
- `await Task.WhenAll(...)` followed by unpacking results by hand: use `Join` or `TraverseParallel`.
- A chain of `if (!result.IsSuccess) return ...`: use `Bind`/`Map` or query syntax.
- Manual batching of an async stream: use `Buffer`. Manual pagination: use `UnfoldAsync`.

## Gotchas

- `Join` on tasks returns a tuple: the following `Map` receives it as one value (`pair.Item1`, `pair.Item2`), not as separate lambda parameters.
- For `Option` and `Result`, task `Join`, `SequenceParallel` and `TraverseParallel` stop at the first observed `None`, `Failure`, exception or cancellation. Already completed tasks are checked in input order, then the first reported completion wins. Success keeps input order. Other tasks keep running; later faults are observed, not reported.
- `Bind` takes a function returning `Result`; for a function returning `Task<Result>` call `BindAsync`.
- `Sequence`/`Traverse` on `Result` stop at the first failure. For all errors use `Validation`.
- The `*Parallel` operators start every task at once: bound the fan-out for large inputs, or use `Buffer` or a `BulkheadPolicy` (see `core-resilience.md`).
- Pipeline and step names become span names and metric tags: use fixed values, never per-request data. `ValidationPipeline` has no names, observers or telemetry.

API index: `Sequence`, `Traverse`, `SequenceAsync`, `TraverseAsync`, `SequenceParallel`, `TraverseParallel`, `Choose`, `ChooseMap`, `ChooseMapAsync`, `ChooseAsync`, `ChooseParallel`, `Partition`, `PartitionAsync`, `PartitionParallel`, `CollectErrors`, `Join`, `ZipWith`, `ZipWithAsync`, `Apply`, `Pipe`, `PipeAsync`, `Compose`, `ComposeAsync`, `PipeExtensions`, `ComposeExtensions`, `Pipeline`, `ValidationPipeline`, `Then`, `ThenAsync`, `Validate`, `ValidateAsync`, `Build`, `Observe`, `IPipelineObserver`, `PipelineStep`, `StepStarting`, `StepCompleted`, `TaskOptionExtensions`, `TaskResultExtensions`, `TaskValidationExtensions`, `AsyncEnumerableExtensions`, `AsyncEnumerableOptionExtensions`, `AsyncEnumerableResultExtensions`, `AsyncEnumerableValidationExtensions`, `AsyncEnumerableTypeConversionExtensions`, `MapAsync`, `FilterAsync`, `BindAsync`, `Tap`, `TapAsync`, `Scan`, `ScanAsync`, `Unfold`, `UnfoldAsync`, `Buffer`, `ForEachAsync`, `MapOption`, `MapOptionAsync`, `BindOption`, `BindOptionAsync`, `FirstOrNoneAsync`, `SingleOrNoneAsync`, `LastOrNoneAsync`, `MapResult`, `MapResultAsync`, `BindResult`, `BindResultAsync`, `TapResult`, `TapResultError`, `ChooseResults`, `MapValid`, `MapValidAsync`, `TapValid`, `TapInvalid`, `ChooseValid`, `ToOptionStream`, `ToResultStream`, `ToEitherStream`, `ToValidationStream`.
