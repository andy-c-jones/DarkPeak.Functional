# Pipeline & Composition

DarkPeak.Functional provides three levels of function composition:

1. **Pipe** — pass a value into a function (`value.Pipe(f)`)
2. **Compose** — combine two functions into one (`f.Compose(g)`)
3. **Pipeline Builder** — construct reusable multi-step Result-based workflows

## Pipe

`Pipe` feeds a value into a function, enabling left-to-right reading of transformations (like F#'s `|>` operator):

```csharp
using DarkPeak.Functional;

var result = "  hello world  "
    .Pipe(s => s.Trim())
    .Pipe(s => s.ToUpper())
    .Pipe(s => s.Split(' '))
    .Pipe(words => words.Length);
// 2
```

### Async Pipe

```csharp
var result = await userId
    .PipeAsync(id => FetchUserAsync(id));
```

## Compose

`Compose` merges two functions into a single function — the output of the first feeds into the input of the second:

```csharp
using DarkPeak.Functional;

Func<string, string> trim = s => s.Trim();
Func<string, string> upper = s => s.ToUpper();

var trimAndUpper = trim.Compose(upper);
trimAndUpper("  hello  "); // "HELLO"
```

### Async Compose

Compose a sync function with an async function:

```csharp
Func<string, string> parse = s => s.Trim();
Func<string, Task<User>> lookup = name => FindUserAsync(name);

var pipeline = parse.ComposeAsync(lookup);
var user = await pipeline("  alice  ");
```

### Result-aware Compose

Compose two Result-returning functions — short-circuits on failure:

```csharp
Func<string, Result<int, Error>> parse = s =>
    int.TryParse(s, out var n)
        ? Result.Success<int, Error>(n)
        : Result.Failure<int, Error>(new ValidationError { Message = "Not a number" });

Func<int, Result<int, Error>> validate = n =>
    n > 0
        ? Result.Success<int, Error>(n)
        : Result.Failure<int, Error>(new ValidationError { Message = "Must be positive" });

var parseAndValidate = parse.Compose(validate);
parseAndValidate("42");  // Success(42)
parseAndValidate("-1");  // Failure("Must be positive")
parseAndValidate("abc"); // Failure("Not a number")
```

### Option-aware Compose

Compose two Option-returning functions — short-circuits on None:

```csharp
Func<string, Option<int>> tryParse = s =>
    int.TryParse(s, out var n) ? Option.Some(n) : Option.None<int>();

Func<int, Option<string>> lookupName = id =>
    id == 1 ? Option.Some("Alice") : Option.None<string>();

var parseAndLookup = tryParse.Compose(lookupName);
parseAndLookup("1");   // Some("Alice")
parseAndLookup("2");   // None
parseAndLookup("abc"); // None
```

## Pipeline Builder

For complex, reusable workflows, use the fluent `Pipeline.Create<TInput, TError>()` builder. Each step is a `Then` call that takes the previous step's output and returns a `Result`:

```csharp
using DarkPeak.Functional;

var process = Pipeline.Create<string, ValidationError>()
    .Then(input => int.TryParse(input, out var n)
        ? Result.Success<int, ValidationError>(n)
        : Result.Failure<int, ValidationError>(
            new ValidationError { Message = "Not a number" }))
    .Then(n => n > 0
        ? Result.Success<int, ValidationError>(n)
        : Result.Failure<int, ValidationError>(
            new ValidationError { Message = "Must be positive" }))
    .Then(n => $"Value: {n}")  // plain mapping — auto-wrapped in Success
    .Build();

process("42");  // Success("Value: 42")
process("-1");  // Failure("Must be positive")
process("abc"); // Failure("Not a number")
```

### Mixed Sync and Async

Once you call `ThenAsync`, the pipeline transitions to async mode permanently:

```csharp
var pipeline = Pipeline.Create<int, Error>()
    .Then(id => id > 0
        ? Result.Success<int, Error>(id)
        : Result.Failure<int, Error>(
            new ValidationError { Message = "Invalid ID" }))
    .ThenAsync(id => FetchUserAsync(id))     // now async
    .Then(user => user.Email)                 // sync step still works
    .ThenAsync(email => SendWelcomeAsync(email))
    .Build();

var result = await pipeline(42);
```

The built function is reusable — call it multiple times with different inputs.

### Naming Pipelines and Steps

Give the pipeline a name and each step a name so that logs, traces and metrics say which step did what. Every `Then` and `ThenAsync` has an overload that takes the step name first:

```csharp
var checkout = Pipeline.Create<Order, Error>("checkout")
    .Then("validate", order => Validate(order))
    .Then("price", order => order with { Total = Price(order) })
    .ThenAsync("charge", order => ChargeAsync(order))
    .Build();
```

Steps added without a name are called `step_1`, `step_2` and so on, by position. Use fixed names: they become metric tags, so do not build them from request data. Names do not change how the pipeline runs.

### Observing Steps

`Observe` adds an `IPipelineObserver` that is told when each step starts and when it completes, with the elapsed time and the error if the step failed. It is the extension point the [Logging](logging.md) package uses for `WithLogging(logger)`:

```csharp
var checkout = Pipeline.Create<Order, Error>("checkout")
    .Observe(new MetricsObserver())
    .WithLogging(logger)            // from DarkPeak.Functional.Logging
    .Then("validate", order => Validate(order))
    .Build();

sealed class MetricsObserver : IPipelineObserver
{
    public void StepStarting(PipelineStep step) { }

    public void StepCompleted(PipelineStep step, TimeSpan elapsed, Error? error) =>
        Metrics.Record(step.StepName, elapsed, failed: error is not null);
}
```

- Observers are additive and apply to the whole pipeline, whatever the order of the builder calls.
- An observer is only called for steps that run. When a step fails, the later steps are skipped and are not reported.
- If a step throws, the exception propagates unchanged and `StepCompleted` is not called. Only `Result` outcomes are reported.
- Observers run on the thread that runs the step, so keep them fast.

### Traces and Metrics

Built pipelines also emit a `pipeline` span, a `pipeline.step` span for each step and a `darkpeak.functional.pipeline.step.duration` histogram. A run checks once whether an observer is registered or anything subscribes, and uses the plain step composition when nothing does, so an unobserved pipeline allocates and costs the same as before. See [OpenTelemetry](telemetry.md).

## When to Use What

| Approach | Best for |
|---|---|
| `Pipe` | Ad-hoc, inline transformations |
| `Compose` | Building small, composable function building blocks |
| `Pipeline.Create` | Complex, reusable multi-step workflows with error handling |

> **Note:** `Pipe`, `Compose`, and `Pipeline` are inherently **sequential** — each step depends on the output of the previous step. If you need to run independent operations concurrently and combine the results, use [`Join`](join.md) instead. See also [Orchestration — Concurrency](orchestration.md#concurrency).
