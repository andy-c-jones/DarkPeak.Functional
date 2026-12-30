# Migrating to 2.0

DarkPeak.Functional 2.0 is a breaking release for .NET 11 and C# 15. C# 15 can now express closed hierarchies and unions directly, so the library no longer ships its own union types. It keeps the types that define how computations compose, fail, accumulate errors and recover.

## At a Glance

| Area | 1.x | 2.0 |
|---|---|---|
| Target framework | `net10.0` | `net11.0` (C# 15 is the default language version) |
| Packages | Eight packages at 1.x | The same eight packages, versioned together on the 2.x line, plus the new `DarkPeak.Functional.Logging` and `DarkPeak.Functional.OpenTelemetry` |
| `Option`, `Result`, `Validation`, `Either` | `abstract record` | `closed record`: switches over the cases are exhaustive, and other assemblies cannot add cases |
| `Error` | Open base record | Unchanged: still open, so your own error types keep working |
| `Error.Metadata`, `ValidationError.Errors`, `UnrecognizedError.AdditionalProperties` | Mutable `Dictionary<,>`, shared with the caller | `IReadOnlyDictionary<,>` holding the error's own copy (field messages are copied on every read, JSON values are cloned); assign any dictionary when you create the error; use `with` to change it |
| `OneOf<T1, ..., T8>` and `OneOf.First(...)` etc. | Shipped | Removed: declare a C# `union` in your own assembly |
| `either.ToOneOf()` / `oneOf.ToEither()` | Shipped | Removed: every other Option, Result and Either conversion is unchanged |
| `Map`, `Filter`, `Bind` on `IAsyncEnumerable<T>` with synchronous delegates | Aliases for `Select`, `Where`, `SelectMany` | Removed: call `Select`, `Where`, `SelectMany` |
| `Timeout.Create()` | Entry point for timeout policies | Removed: call `TimeoutPolicy.Create()` |
| `TimeoutPolicy`, `CircuitBreakerPolicy`, `BulkheadPolicy`, `ResiliencePolicy` builder methods | Generic over `TError`, cast their own errors at run time | `Result<T, Error>` only: a narrower error is a compile error, so widen it with `MapError` |
| `TimeoutError` in `ToIResult` and `ToProblemDetails` | 500 Internal Server Error | 504 Gateway Timeout |
| `CircuitBreakerOpenError`, `BulkheadRejectedError` in `ToIResult` and `ToProblemDetails` | 500 Internal Server Error | 503 Service Unavailable, with `Retry-After` from the open circuit's `RetryAfter` |
| `HttpClientExtensions` without `JsonSerializerOptions` | `JsonSerializerOptions.Default` for reads and for `PostResultAsync` / `PutResultAsync` bodies (case-sensitive, PascalCase) | `JsonSerializerOptions.Web` everywhere (case-insensitive reads, camelCase bodies) |
| `HttpClientExtensions` error for a response with an empty body | `Message` was the empty body | `Message` falls back to the reason phrase or the standard status text; `HttpError.ReasonPhrase` is the response's own value |
| Dapper query, execute and transaction methods | No `CancellationToken` | Optional `cancellationToken` last parameter; caller cancellation throws `OperationCanceledException` instead of returning a `DatabaseError` |
| `Memoize.FuncAsync` with a cache provider, `MemoizeResult.FuncAsync` | Concurrent misses could each run the function; `MemoizeResult` called the provider's synchronous `Get` and `Set` | One computation per key at a time, shared by concurrent callers; `GetAsync` and `SetAsync` |
| `Join` on `Task<Result<T, TError>>` | Waited for every task, then returned the first failure in argument order | Returns the first failure, or throws the first exception, as soon as it happens; the other tasks keep running |

Everything else stays: `Match`, `MatchAsync`, LINQ support, `Unit`, pipelines, validation, resilience policies, caching and all integration packages.

Projects that still target .NET 10 should stay on the 1.x packages.

## Closed Option, Result, Validation and Either

The four base types are now C# 15 `closed record` types. Their cases (`Some`/`None`, `Success`/`Failure`, `Valid`/`Invalid`, `Left`/`Right`) are unchanged, as are factories, equality, `Map`, `Bind`, `Match` and LINQ.

### Switch expressions are exhaustive

A switch over the cases no longer needs a discard arm:

```csharp
public static string Outcome(Result<int, Error> result) => result switch
{
    Success<int, Error>(var value) => $"Got {value}",
    Failure<int, Error>(PendingApproval) => "Waiting for approval",
    Failure<int, Error>(var error) => $"Failed: {error.Message}",
};
```

If you leave a case out, the compiler reports `CS8509` and names the missing case, for example `'DarkPeak.Functional.Failure<int, DarkPeak.Functional.Error>' is not covered`. Turn that warning into an error with `<WarningsAsErrors>CS8509</WarningsAsErrors>` (or `TreatWarningsAsErrors`) to make adding a missing arm mandatory.

Avoid catch-all `_` arms: they compile, but they hide exactly the mistake the closed hierarchy now catches. If the input itself is nullable (`Result<int, Error>?`), the compiler asks for a `null` arm (`CS8655`).

Result pipelines are still the recommended way to compose work. A switch is just another way to write the final branch:

```csharp
var result = await FetchUserAsync(userId)   // Task<Result<User, Error>>
    .Map(user => user.Email);

var message = result switch
{
    Success<string, Error>(var email) => $"Valid: {email}",
    Failure<string, Error>(var error) => $"Error: {error.Message}",
};
```

### Custom subtypes of the four base types

Subclasses declared outside DarkPeak.Functional no longer compile (`CS9382: cannot use a closed type 'Result<T, TError>' from another assembly as a base type`). Move the extra state into your domain instead:

- For an extra failure reason, derive from `Error`, which stays open, and return it in a `Failure`, as `PendingApproval` does above:

  ```csharp
  public sealed record PendingApproval : Error;

  Result<Receipt, Error> pending = new PendingApproval { Message = "Awaiting approval" };
  ```

- For an extra state that is not a failure, wrap the existing type in your own union, for example `public union OrderState(Draft, Result<Receipt, Error>);`.

## Replacing OneOf with C# Unions

Declare a named union in the assembly that owns the domain, use type patterns instead of `IsTn`/`AsTn`, and use exhaustive switch expressions instead of positional `Match` handlers.

A union is a new type, not an alias for `OneOf`, so code that exposed `OneOf` in public signatures must be recompiled against the new signatures.

### Match becomes a switch

Before (1.x):

```csharp
public static string Describe(OneOf<string, int> label) =>
    label.Match(
        text => $"Text: {text}",
        number => $"Number: {number}");
```

After (2.0):

```csharp
public union Label(string, int);

public static string Describe(Label label) => label switch
{
    string text => $"Text: {text}",
    int number => $"Number: {number}",
    null => throw new ArgumentException("The label was not initialized.", nameof(label)),
};
```

`default(Label)` holds no value and matches the `null` arm. The compiler does not require that arm, so add it deliberately and throw an `ArgumentException`; otherwise a default union fails with a `SwitchExpressionException` at runtime.

### Use distinct case types

`OneOf<string, string>` cannot tell an email address from a phone number by type. Give each case its own record:

```csharp
public sealed record Email(string Address);
public sealed record Phone(string Number);
public union ContactPoint(Email, Phone);

public static string Contact(ContactPoint contact) => contact switch
{
    Email email => $"Email {email.Address}",
    Phone phone => $"Call {phone.Number}",
    null => throw new ArgumentException("The contact point was not initialized.", nameof(contact)),
};
```

### IsTn / AsTn become type patterns

Before:

```csharp
if (value.IsT3)
{
    return value.AsT3 ? "enabled" : "disabled";
}
```

After:

```csharp
if (value is bool flag)
{
    return flag ? "enabled" : "disabled";
}
```

### MatchAsync

Return a task from each arm and await the selected one.

Before:

```csharp
public static Task<string> DescribeAsync(OneOf<string, int, bool> value) =>
    value.MatchAsync(
        text => DescribeTextAsync(text),
        number => DescribeNumberAsync(number),
        flag => Task.FromResult($"Flag: {flag}"));
```

After:

```csharp
public union Setting(string, int, bool);

public static async Task<string> DescribeAsync(Setting value) =>
    await (value switch
    {
        string text => DescribeTextAsync(text),
        int number => DescribeNumberAsync(number),
        bool flag => Task.FromResult($"Flag: {flag}"),
        null => throw new ArgumentException("The setting was not initialized.", nameof(value)),
    });
```

### MapSecond, ReduceThird and similar

Switch into the output type you want and run the transformation only in the matching arm.

Before:

```csharp
OneOf<string, int, bool> doubled = input.MapSecond(number => number * 2);
OneOf<string, int> reduced = input.ReduceThird(flag => flag ? "enabled" : 0);
```

After:

```csharp
public union SmallSetting(string, int);

Setting doubled = input switch
{
    int number => number * 2,
    string text => text,
    bool flag => flag,
    null => throw new ArgumentException("The setting was not initialized.", nameof(input)),
};

SmallSetting reduced = input switch
{
    string text => text,
    int number => number,
    bool flag => flag ? "enabled" : 0,
    null => throw new ArgumentException("The setting was not initialized.", nameof(input)),
};
```

### LINQ over the last case

`OneOf` queries ran over the last type argument. For two cases use `Either` (queries run over `Right`), or `Result` when the other case is a typed failure. For more cases, write the transition explicitly with a switch.

Before:

```csharp
OneOf<string, int> input = 21;

var query =
    from x in input
    from y in (OneOf<string, int>)(x * 2)
    select y + 1;
```

After:

```csharp
Either<string, int> input = 21;

var query =
    from x in input
    from y in Either.Right<string, int>(x * 2)
    select y + 1;

var text = query.Match(left => left, right => right.ToString()); // "43"
```

### Either interop

Before:

```csharp
OneOf<string, int> oneOf = either.ToOneOf();
Either<string, int> roundTrip = oneOf.ToEither();
```

After:

```csharp
public union Choice(string, int);

Choice choice = either.Match<Choice>(left => left, right => right);

Either<string, int> roundTrip = choice switch
{
    string text => Either.Left<string, int>(text),
    int number => Either.Right<string, int>(number),
    null => throw new ArgumentException("The choice was not initialized.", nameof(choice)),
};
```

`Either` is still the right type when the left side is not an `Error`, when `Bind` and query expressions should operate on the right, or when both sides have the same payload type (`Left` and `Right` stay distinct, and `Merge` returns the value from either side).

### Persisted or public payloads

Compare real JSON fixtures before you replace a `OneOf` in a contract. In .NET 11, `System.Text.Json` serializes the active union value: `Label` holding `"hello"` becomes `"hello"`, and holding `42` becomes `42`, and those values deserialize back. Two object-shaped cases are ambiguous: deserializing `{"Address":"a@b.c"}` into `ContactPoint` throws `JsonException: JSON value type 'Object' is ambiguous for union type 'ContactPoint' because multiple case types can use this value type`. Classify such unions explicitly with `[JsonUnion(TypeClassifier = ...)]` and a `JsonTypeClassifier`, or keep a stable DTO at the boundary.

## Error Metadata and Field Errors

`Error.Metadata` is now `IReadOnlyDictionary<string, object>?` and `ValidationError.Errors` is now `IReadOnlyDictionary<string, string[]>?`. In 1.x both were `Dictionary` properties on otherwise immutable records. An error is a value that is shared freely (kept in a static field, logged, passed through a pipeline or to several handlers), so any holder could add, replace or remove entries and every other holder saw the change. Now that cannot compile.

A read-only interface alone would still share the caller's dictionary, so each error also keeps its own copy, taken when the error is created:

- Changing the dictionary you assigned, or one of its arrays, no longer changes the error.
- The dictionaries you read back cannot be changed, even by casting them to `IDictionary<,>`.
- Every read of a field's messages in `ValidationError.Errors` returns a new array, so writing into it does not change the error. That includes arrays reached through the indexer, `TryGetValue`, `Values` or enumeration, and the arrays that `ToValidationProblemDetails()` passes to ASP.NET Core.
- The copy keeps the key comparer of a source `Dictionary`, such as `StringComparer.OrdinalIgnoreCase`.
- The `Metadata` copy is shallow. Its values are not cloned, so store values that do not change, such as strings, numbers and records.

Errors derived with `with` share the copy. Records still compare these properties by reference, so two errors created separately from the same dictionary instance, which were `==` in 1.x, are no longer equal.

Creating an error does not change. A `Dictionary` initializer, `ToDictionary` and frozen or immutable dictionaries all assign:

```csharp
var error = new ValidationError
{
    Message = "Invalid order",
    Errors = new Dictionary<string, string[]> { ["Quantity"] = ["must be positive"] },
    Metadata = new Dictionary<string, object> { ["orderId"] = "o-1" },
};
```

Code that changed an existing error no longer compiles (`CS0200` for the indexer, `CS1061` for `Add` or `Remove`). Create a new error with `with` instead:

Before:

```csharp
error.Metadata!["attempt"] = 2;
```

After:

```csharp
var retried = error with
{
    Metadata = new Dictionary<string, object>(error.Metadata ?? new Dictionary<string, object>()) { ["attempt"] = 2 },
};
```

Code that passed the property to an API taking `Dictionary<,>` or `IDictionary<,>` needs a copy, for example `error.Errors?.ToDictionary()`. ASP.NET Core's `Results.ValidationProblem` and `HttpValidationProblemDetails` accept the read-only dictionary as it is. JSON is unchanged: both properties serialize and deserialize as before, and `Metadata` values still read back as `JsonElement`.

### `UnrecognizedError.AdditionalProperties` is read-only too

`UnrecognizedError.AdditionalProperties` is now `IReadOnlyDictionary<string, JsonElement>?` instead of `Dictionary<string, JsonElement>?`. In 1.x the properties of an unknown error payload could be added, replaced or removed after it was read, by any code holding the error. Now the error keeps its own read-only copy, like `Metadata`: changing the dictionary you assign does not change the error, the dictionary you read back throws `NotSupportedException` if cast to `IDictionary<,>` and changed, and each `JsonElement` is cloned, so disposing the `JsonDocument` it came from does not break the error.

The wire format does not change. The unknown properties are read from beside `message` and `code` and written back there, through reflection-based serialization and source-generated contexts alike. Code that changed the dictionary creates a new error instead, and code that needs a `Dictionary` copies it, for example `error.AdditionalProperties?.ToDictionary()`.

## Async Streams

`Map`, `Filter` and `Bind` on `IAsyncEnumerable<T>` only forwarded to the .NET async LINQ operators. Call those operators directly:

Before:

```csharp
var values = source
    .Filter(x => x % 2 == 1)
    .Map(x => x * 10)
    .Bind(x => AsyncEnumerable.Range(x, 2));
```

After:

```csharp
var values = source
    .Where(x => x % 2 == 1)
    .Select(x => x * 10)
    .SelectMany(x => AsyncEnumerable.Range(x, 2));
```

These stay: `MapAsync`, `FilterAsync` and `BindAsync` (they take `Task`-returning delegates and a cancellation token), `Buffer` (it yields `IReadOnlyList<T>` batches, not arrays like `Chunk`), `Tap`, `Scan`, `Unfold`, `ForEachAsync`, `Choose`, `FirstOrNoneAsync` and the Option, Result and Validation stream operations.

## Resilience Policies

### `Timeout.Create()` becomes `TimeoutPolicy.Create()`

The static `Timeout` class is removed. With implicit usings, which every SDK-style project enables by default, `Timeout` also names `System.Threading.Timeout`, so `Timeout.Create()` failed with `CS0104: 'Timeout' is an ambiguous reference` unless you added a `using` alias. The factory now lives on the policy type itself:

Before:

```csharp
var deadline = Timeout.Create().WithTimeout(TimeSpan.FromSeconds(5));
```

After:

```csharp
var deadline = TimeoutPolicy.Create().WithTimeout(TimeSpan.FromSeconds(5));
```

Remove any `using Timeout = DarkPeak.Functional.Timeout;` alias you added to work around the clash.

### Policies that add their own errors take `Result<T, Error>`

`TimeoutPolicy`, `CircuitBreakerPolicy` and `BulkheadPolicy` now run operations that return `Result<T, Error>`, and return `Result<T, Error>`, like the new `RateLimitPolicy`. The `ResiliencePolicy` builder methods (`WithTimeout`, `WithRetry`, `WithRateLimit`, `WithCircuitBreaker` and `WithBulkhead`) are now extension methods on `ResiliencePolicyBuilder<Error>`, so `ResiliencePolicy.Create<Error>()` is the builder to use.

In 1.x these policies accepted any `TError` and cast their own error (`TimeoutError`, `CircuitBreakerOpenError` or `BulkheadRejectedError`) to it. With a narrower error type, such as `Result<Order, NotFoundError>`, the code compiled and then threw `InvalidCastException` the first time the policy timed out, opened or rejected a call. In 2.0 the same code does not compile. `RetryPolicy` never creates an error, so it still accepts any `TError`.

The composite had a second problem: `ResiliencePolicy<Error>.ExecuteAsync` accepted an operation returning `Result<Order, NotFoundError>` through its plain-value overload and returned it as a successful value, `Success(Failure(...))`, so the failure was lost. That call is now a compile error (`CS0619`) that tells you to widen the error.

Widen a narrower error with `MapError`:

Before:

```csharp
// FindOrderAsync returns Task<Result<Order, NotFoundError>>
var order = await timeout.ExecuteAsync(ct => FindOrderAsync(id, ct));
// 1.x: InvalidCastException when the timeout expires
```

After:

```csharp
Result<Order, Error> order = await timeout.ExecuteAsync(ct => FindOrderAsync(id, ct).MapError(error => (Error)error));
```

Drop the error type from explicit type arguments. The plain-value overloads now infer their type arguments, so you rarely need any:

Before:

```csharp
var text = await timeout.ExecuteAsync<string, Error>(ct => File.ReadAllTextAsync("data.json", ct));
```

After:

```csharp
var text = await timeout.ExecuteAsync(ct => File.ReadAllTextAsync("data.json", ct));
```

The alternative, an overload taking a `Func<Error, TError>` to map the policy's own error into your error type, was rejected: it would double every `ExecuteAsync` overload and make you squeeze `TimeoutError` or `CircuitBreakerOpenError` (with its `RetryAfter`) into a domain error that cannot hold them. Widening keeps every error intact and matches `RateLimitPolicy`.

### Cancelling a queued bulkhead call throws instead of rejecting

In 1.x, cancelling the token of a call waiting in a bulkhead queue returned a `BulkheadRejectedError` failure, and it counted as a rejection: `OnRejected` ran, `WithLogging` logged `BulkheadRejected` and the `darkpeak.functional.bulkhead.rejections` counter went up, even though the queue was not full. A dashboard or alert on rejections therefore also counted clients that went away. In 2.0 caller cancellation propagates as `OperationCanceledException`, as it does from `TimeoutPolicy`, `RetryPolicy`, `RateLimitPolicy` and the Mediator exception handler, with no rejection callback, log or measurement. A token that is already cancelled when `ExecuteAsync` is called also throws, without running the operation, even if a slot is free.

Before:

```csharp
var result = await bulkhead.ExecuteAsync(ct => LoadAsync(ct), cancelledWhileQueued);
// 1.x: Failure(BulkheadRejectedError), OnRejected ran
```

After:

```csharp
var result = await bulkhead.ExecuteAsync(ct => LoadAsync(ct), cancelledWhileQueued);
// 2.0: throws OperationCanceledException, OnRejected does not run
```

If you matched on `BulkheadRejectedError` to detect a client that went away, catch `OperationCanceledException` instead.

### A half-open circuit breaker admits one probe at a time

In 1.x, `HalfOpen` let every call through until one of them completed, so a burst of traffic arriving after the reset timeout hit a dependency that was still recovering, which is what the breaker exists to prevent. In 2.0 the first call after the reset timeout is the only one that runs. Calls that arrive while it is in progress are rejected at once with `CircuitBreakerOpenError`, with `RetryAfter` set to `null` because the probe's duration is unknown. The probe's success closes the circuit and its failure reopens it, as before. A probe that throws, that fails with an error `WithBreakWhen` ignores, or whose `WithBreakWhen` predicate throws, leaves the circuit half-open, and the next call becomes the probe.

Only the probe decides the half-open outcome. In 1.x, a slow call admitted while the circuit was still closed could finish after it opened: a late success closed the circuit at once, and a late failure reopened it or counted towards the next threshold. In 2.0 the breaker records the period each call was admitted in, and a call that completes after the circuit has changed state is ignored. Its caller still receives its result, but it cannot close, reopen or count against the circuit.

Callers that retry `CircuitBreakerOpenError` keep working. Give the operation a deadline and honour its token, because a probe that never completes keeps the circuit half-open and rejecting.

## ASP.NET Integration

### `TimeoutError` maps to 504 Gateway Timeout

`ToIResult`, `ToCreatedResult`, `ToNoContentResult` and `ToProblemDetails` now map `TimeoutError` to `504 Gateway Timeout` with the title `Gateway Timeout`. In 1.x it fell through to `500 Internal Server Error`, so a downstream call that ran out of time looked like a bug in your service, and clients, proxies and dashboards that treat 504 as a retryable upstream condition could not tell the difference. A 504 says what happened: the server, acting as a gateway to a dependency, did not get a response in time. It sits next to the existing `ExternalServiceError` → 502 mapping.

If a client or test asserted on 500 for a timeout, expect 504. If you want a different status, map `TimeoutError` yourself before calling `ToIResult`.

### An open circuit and a full bulkhead map to 503 Service Unavailable

`ToIResult`, `ToCreatedResult`, `ToNoContentResult` and `ToProblemDetails` now map `CircuitBreakerOpenError` and `BulkheadRejectedError` to `503 Service Unavailable` with the title `Service Unavailable`. In 1.x both fell through to `500 Internal Server Error`. Neither means the service is broken: an open circuit is protecting a failing dependency and a full bulkhead is shedding load, so a client or proxy should back off and try again, which is what 503 tells it.

When a `CircuitBreakerOpenError` carries a nonnegative `RetryAfter` (the time until the circuit lets a trial request through), the executing `IResult` also sends `Retry-After`, rounded up to whole seconds, as it already does for `RateLimitError` and 429. A half-open circuit that is waiting for its trial request has no `RetryAfter`, and `BulkheadRejectedError` carries no delay, so those responses have no header.

```http
HTTP/1.1 503 Service Unavailable
Retry-After: 30
Content-Type: application/problem+json

{ "title": "Service Unavailable", "status": 503, "detail": "Circuit breaker is open. Requests are being rejected." }
```

If a client, test or dashboard expected 500 for these errors, expect 503. To keep another status, map the error yourself before calling `ToIResult`.

## HTTP Client Extensions

### JSON defaults to `JsonSerializerOptions.Web`

When you pass no `JsonSerializerOptions`, every `HttpClientExtensions` method now reads response bodies and writes request bodies with `JsonSerializerOptions.Web`, the defaults that .NET's own `ReadFromJsonAsync`, `PostAsJsonAsync` and `JsonContent` use. In 1.x the helpers fell back to `JsonSerializerOptions.Default`, which matches property names case-sensitively. A camelCase response such as `{"id":7,"name":"Widget"}`, which ASP.NET Core and most JSON APIs produce, then deserialized into a record full of default values and still returned `Success`, so the data loss went unnoticed. Writing was inconsistent too: `PostResultAsync` and `PutResultAsync` wrote PascalCase, while their `configure` overloads and `PatchResultAsync` wrote camelCase.

In 2.0 reads are case-insensitive and every request body is camelCase:

Before:

```csharp
var item = await httpClient.GetResultAsync<Item>("/api/items/7");
// 1.x with {"id":7,"name":"Widget"}: Success(Item { Id = 0, Name = null })

await httpClient.PostResultAsync<Item>("/api/items", new Item(7, "Widget"));
// 1.x request body: {"Id":7,"Name":"Widget"}
```

After:

```csharp
var item = await httpClient.GetResultAsync<Item>("/api/items/7");
// 2.0 with {"id":7,"name":"Widget"}: Success(Item { Id = 7, Name = Widget })

await httpClient.PostResultAsync<Item>("/api/items", new Item(7, "Widget"));
// 2.0 request body: {"id":7,"name":"Widget"}
```

If you already pass options, nothing changes. If you call an API that requires PascalCase request bodies, pass `JsonSerializerOptions.Default` (or your own options) to the call.

### Error messages are never blank

The errors built from a non-success response used the body as `Message` and meant to fall back to the reason phrase, but an empty body reads as `""`, not `null`, so the fallback never applied. A 404 with no body became `NotFoundError { Message = "" }`, which logged and rendered as a blank error. In 2.0 a body that is empty, whitespace or unreadable falls back to the reason phrase, then to the standard text for the status code (`Not Found`), and for a status code without standard text to `HTTP 418 with no response body or reason phrase.`. This applies to every mapped status code.

Before:

```csharp
var result = await httpClient.GetResultAsync<Item>("/api/items/7");
// 1.x with 404 and no body: Failure(NotFoundError { Message = "", Code = "404" })
```

After:

```csharp
var result = await httpClient.GetResultAsync<Item>("/api/items/7");
// 2.0 with 404 and no body: Failure(NotFoundError { Message = "Not Found", Code = "404" })
```

The raw values do not change: `HttpError.ResponseBody` and `ExternalServiceError.InnerMessage` are still the body exactly as read. `HttpError.ReasonPhrase` is now exactly the reason phrase the response reported. In 1.x a status code without standard text and no reason phrase, such as 418, got the status number (`"418"`); now it is `null`. Read the numeric status from `StatusCode` or `Code`.

## Dapper

### Every method takes a `CancellationToken`

`QueryResultAsync`, `QuerySingleResultAsync`, `QuerySingleOrDefaultResultAsync`, `QueryFirstResultAsync`, `QueryFirstOrDefaultResultAsync`, `ExecuteResultAsync` and `ExecuteScalarResultAsync` take an optional `cancellationToken` as their last parameter and pass it to Dapper in a `CommandDefinition`. Both `ExecuteInTransactionAsync` overloads take one after `isolationLevel`, and use it to open the connection, begin the transaction and check before the commit. In 1.x a database call could not be cancelled: when a client went away, its query kept running until it finished or timed out.

The parameter is optional and last, so existing calls compile and behave as before. Pass the token by name:

```csharp
var orders = await connection.QueryResultAsync<Order>(
    "SELECT * FROM orders WHERE status = @Status",
    new { Status = "pending" },
    cancellationToken: cancellationToken);
```

Caller cancellation throws `OperationCanceledException` instead of returning a `DatabaseError`, as it does for the bulkhead, the rate limiter and the Mediator exception handler in 2.0. Cancelling is not a database failure, so code that retries, logs or maps `DatabaseError` should not see it. An `OperationCanceledException` thrown while the token is not cancelled is still returned as a `DatabaseError`, as in 1.x. In a transaction, cancellation rolls the transaction back before the exception propagates, including when the token is cancelled by the time the delegate succeeds. See [Dapper](dapper.md#cancellation).

## Joining Tasks

### `Join` on tasks of `Result` returns the first failure without waiting

The `Join` overloads on `Task<Result<T, TError>>` (arities 2 to 8) were documented as failing fast, but they awaited `Task.WhenAll` and only then picked the first failure in argument order. A request that failed after 10 ms still waited for a slow sibling that took 30 seconds, and a failing call could not shorten a fan-out.

In 2.0 `Join` returns as soon as a task completes with a `Failure`, and throws as soon as a task throws or is canceled. Tasks that had already finished when `Join` was called are checked in argument order, as before; after that the first failure to complete wins, so with several late failures you may get a different error than in 1.x. Tasks that complete together before `Join` resumes follow the first one in argument order.

`Join` has no cancellation token, so the other tasks keep running. An exception they throw later is observed by `Join`, so it does not raise `TaskScheduler.UnobservedTaskException`, but it is not reported to you. Pass a token to the operations and cancel it when the join fails if they should stop; see [Join](join.md#when-a-result-task-fails). The `Option` and `Validation` overloads are unchanged and still wait for every task.

## Caching

### Concurrent misses share one computation with a cache provider

`Memoize.FuncAsync` with `WithCacheProvider` now runs the function once for concurrent calls that miss the same key, as it already did without a provider. In 1.x each concurrent miss read the provider, ran the function and wrote the provider, so a burst of requests for a cold key reached the expensive call, for example a database or an HTTP API, once per request.

`MemoizeResult.FuncAsync` already shared an in-flight call, but a caller that finished could remove a newer in-flight entry for the same key, and two callers could start the function together, so the function sometimes ran more than once per key.

In 2.0 both use one mechanism:

- The first call that misses runs the provider read, the function and the store. Calls for the same key that arrive meanwhile wait for it and receive its result, its exception or its cancellation (a canceled computation cancels every waiting call, with the same token). No lock is held while the provider or the function is awaited, so other keys are not delayed.
- Nothing that fails is cached, as before. A `Memoize.FuncAsync` exception (with a provider) and a `MemoizeResult` `Failure` reach every waiting caller, and the next call runs the function again.
- A call that waits for a computation already in flight raises `CacheEventKind.MemoryHit` and counts as a memory hit in `darkpeak.functional.cache.requests`, as a call that finds the in-flight task without a provider always did. In 1.x every concurrent miss counted as a miss.
- `MemoizeResult.FuncAsync` now reads and writes a provider with `GetAsync` and `SetAsync`. In 1.x it called the synchronous `Get` and `Set`, which blocked a thread on every Redis round trip.

## Behavior Notes

Library code now switches on the cases directly instead of checking `IsSuccess` and calling `Match` with an impossible branch. Valid inputs behave exactly as before. Inputs that break the non-null contracts fail with a clearer exception:

| Situation | 1.x | 2.0 |
|---|---|---|
| A `null` element in `Sequence`, `Traverse`, `Partition`, `Choose`, `CollectErrors` and their async and parallel variants | `NullReferenceException` | `ArgumentException` (`Traverse` and `TraverseAsync` throw `InvalidOperationException` when the function returns `null`) |
| The function passed to `Retry`, `CircuitBreaker` or `MemoizeResult` returns `null` | `NullReferenceException` | `InvalidOperationException`; the call is not retried, the circuit breaker records no outcome and nothing is cached |
| `Apply` receives a `null` validation and the other side is not `Invalid` | `InvalidOperationException` | `SwitchExpressionException` |

`System.Text.Json` serialization changes, so compare any stored or published JSON before upgrading. In 1.x, `Option<T>` serialized as an array because it is an `IEnumerable<T>`: `Some(42)` became `[42]` and `None` became `[]`. It now writes a tagged object: `{"$type":"some","value":42}` and `{"$type":"none"}`. `Result`, `Either` and `Validation` used to write only their `IsSuccess`-style flags, which silently dropped the value or error, and none of the four could be read back. All four now round-trip, and so do the core `Error` types. To keep a plain value or `null` for an optional field, opt in to `CompactOptionJsonConverter<T>`. See [JSON Serialization](json-serialization.md).

The `OnRetry`, `OnStateChange` and `OnRejected` hooks, on the policies and on the `ResiliencePolicy` builders, now add a callback instead of replacing the previous one. In 1.x the last call won and silently dropped earlier ones. In 2.0 every callback runs, in the order it was registered, so integrations such as `WithLogging` from `DarkPeak.Functional.Logging` can add their own without overwriting yours. If a callback throws, the callbacks registered after it do not run.

Before:

```csharp
var retry = Retry.WithMaxAttempts(3)
    .OnRetry((attempt, error) => metrics.RecordRetry(attempt))
    .OnRetry((attempt, error) => logger.LogWarning("Retry {Attempt}", attempt));
// 1.x: only the logger call ran, because it replaced the metrics callback
```

After:

```csharp
var retry = Retry.WithMaxAttempts(3)
    .OnRetry((attempt, error) => metrics.RecordRetry(attempt))
    .OnRetry((attempt, error) => logger.LogWarning("Retry {Attempt}", attempt));
// 2.0: the metrics call runs first, then the logger call
```

If you relied on a later call replacing an earlier one, for example to override a hook configured by shared setup code, register only the callback you want to keep.

The Mediator behaviors `ResultExceptionHandler` and `ResultValidationBehavior` now take the whole response type as their second type parameter instead of the success type, so they are `ResultExceptionHandler<TMessage, TResponse>` and `ResultValidationBehavior<TMessage, TResponse>`, where `TResponse` is a `Result<T, Error>` (the constraint is the new `IFailable<TSelf, TError>` interface, which `Result<T, TError>` implements). In 1.x, `AddDarkPeakMediatorBehaviors()` registered them as open generics over the success type, which a container cannot close for `IPipelineBehavior<TMessage, TResponse>`, so it threw an `ArgumentException` the first time the pipeline was resolved. In 2.0 the same call works for every message that returns a `Result<T, Error>`, and `AddDarkPeakMediatorBehaviors()` needs no change. Only code that names the behavior types, for example to register them for one message, changes:

Before:

```csharp
services.AddSingleton<IPipelineBehavior<CreateOrder, Result<Order, Error>>,
    ResultExceptionHandler<CreateOrder, Order>>();
```

After:

```csharp
services.AddSingleton<IPipelineBehavior<CreateOrder, Result<Order, Error>>,
    ResultExceptionHandler<CreateOrder, Result<Order, Error>>>();
```

`ResultExceptionHandler` no longer converts the caller's cancellation. In 1.x every exception became a `Failure` holding an `InternalError`, including the `OperationCanceledException` thrown when the request's token was cancelled, so a client that disconnected produced an ordinary failure, and an outer telemetry behavior recorded it as an error. In 2.0 an `OperationCanceledException` (or `TaskCanceledException`) thrown while the request's token is cancelled propagates to the caller unchanged, as cancellation does elsewhere in .NET, and `ResultTelemetryBehavior` records it as a cancelled request rather than a failure. An `OperationCanceledException` thrown while the token is not cancelled, such as a timeout inside the handler, is still converted:

Before:

```csharp
var result = await sender.SendResult(new CreateOrder("Widget", 5), cancelledToken);
// 1.x: Failure(InternalError { ExceptionType = "OperationCanceledException" })
```

After:

```csharp
var result = await sender.SendResult(new CreateOrder("Widget", 5), cancelledToken);
// 2.0: throws OperationCanceledException
```

If you matched on `InternalError { ExceptionType: "OperationCanceledException" }` to detect cancellation, catch `OperationCanceledException` around `SendResult` instead.

## Dependencies

- `DarkPeak.Functional.EntityFramework` references `Microsoft.EntityFrameworkCore` 11.x.
- `DarkPeak.Functional.HealthChecks` references `Microsoft.Extensions.Diagnostics.HealthChecks` 11.x.
- `DarkPeak.Functional.Redis` references `StackExchange.Redis` 3.x (1.16.4 was built against 2.x). Check the StackExchange.Redis 3.0 release notes if your application uses the Redis client directly.
- `DarkPeak.Functional.Mediator` no longer references `Microsoft.Extensions.DependencyInjection.Abstractions` as a package, because .NET 11 ships it in the shared framework.
