# Copilot Instructions for DarkPeak.Functional

## Build and Test Commands

```bash
# Build all projects
dotnet build

# Run all tests
dotnet test --solution DarkPeak.Functional.slnx

# Run tests for a single project
dotnet test --solution DarkPeak.Functional.slnx --filter "DarkPeak.Functional.Tests"

# Run a single test by name
dotnet test --solution DarkPeak.Functional.slnx -- --treenode-filter "/*/*/OptionShould/Map_transforms_some_value"

# Run all tests with code coverage (cobertura XML output)
dotnet test --solution DarkPeak.Functional.slnx -- --coverage --coverage-output-format cobertura

# Generate a human-readable coverage report (requires dotnet-reportgenerator-globaltool)
reportgenerator "-reports:tests/**/TestResults/*.cobertura.xml" "-targetdir:coverage-report" "-reporttypes:TextSummary"
cat coverage-report/Summary.txt

# Generate an HTML coverage report for detailed exploration
reportgenerator "-reports:tests/**/TestResults/*.cobertura.xml" "-targetdir:coverage-report" "-reporttypes:Html"
```

## Architecture Overview

This is a .NET 11 functional programming library providing monadic types for railway-oriented programming. All projects target `net11.0` and use C# 15 (the default language version for .NET 11). The solution contains 24 packable libraries, including the ten messaging packages (see "Messaging"), and their test projects. The library targets nullable-enabled C# with strict null reference handling.

### Solution Structure

```
DarkPeak.Functional/
├── Directory.Build.props           # Shared build properties (TFM, nullable, NuGet metadata)
├── GitVersion.yml                  # Version calculation from conventional commits
├── src/
│   ├── DarkPeak.Functional/        # Core: monadic types, resilience policies including local rate limits, and extensions
│   ├── DarkPeak.Functional.DependencyInjection/ # Named policies, validated options binding and memoized function registration
│   ├── DarkPeak.Functional.Http/   # HTTP client extensions wrapping HttpClient in Result<T, Error>
│   ├── DarkPeak.Functional.AspNet/ # ASP.NET integration (ToIResult, ProblemDetails)
│   ├── DarkPeak.Functional.HealthChecks/ # Health check integration for resilience policies
│   ├── DarkPeak.Functional.Logging/ # ILogger integration: Result/Option/Validation log helpers and policy WithLogging
│   ├── DarkPeak.Functional.OpenTelemetry/ # OpenTelemetry builder extensions that subscribe to the core meter and activity source
│   ├── DarkPeak.Functional.Redis/  # Redis distributed cache provider for Memoize
│   ├── DarkPeak.Functional.Dapper/ # Dapper extensions wrapping queries/executes in Result<T, Error>
│   ├── DarkPeak.Functional.EntityFramework/ # EF Core extensions wrapping DbContext operations in Result<T, Error>
│   ├── DarkPeak.Functional.Mediator/ # Mediator integration for CQRS with Result<T, Error>
│   ├── DarkPeak.Functional.Storage/ # IObjectStore contract, StorageKey/StoragePrefix, native local file system store, keyed DI and telemetry
│   ├── DarkPeak.Functional.Storage.AzureBlobs/ # Azure Blob Storage IObjectStore (Azure.Storage.Blobs)
│   ├── DarkPeak.Functional.Storage.S3/ # Amazon S3 IObjectStore (AWSSDK.S3)
│   ├── DarkPeak.Functional.Messaging.Abstractions/ # Messaging contracts, errors and the transport/outbox-store SPI
│   ├── DarkPeak.Functional.Messaging/ # Messaging runtime: consumers, publisher, requester, replay, in-memory transport and store
│   ├── DarkPeak.Functional.Messaging.RabbitMQ/ # RabbitMQ transport
│   ├── DarkPeak.Functional.Messaging.AzureServiceBus/ # Azure Service Bus transport
│   ├── DarkPeak.Functional.Messaging.Kafka/ # Kafka transport
│   ├── DarkPeak.Functional.Messaging.AmazonSqs/ # Amazon SQS transport
│   ├── DarkPeak.Functional.Messaging.Dapper/ # Transactional outbox and inbox on Dapper (PostgreSQL)
│   ├── DarkPeak.Functional.Messaging.EntityFramework/ # Transactional outbox and inbox on EF Core (PostgreSQL, SQLite)
│   ├── DarkPeak.Functional.Messaging.HealthChecks/ # Consumer health checks
│   └── DarkPeak.Functional.Messaging.AspNet/ # Protected operations endpoints for consumers and dead letters
├── tests/
│   ├── DarkPeak.Functional.Tests/
│   ├── DarkPeak.Functional.Http.Tests/
│   ├── DarkPeak.Functional.AspNet.Tests/
│   ├── DarkPeak.Functional.HealthChecks.Tests/
│   ├── DarkPeak.Functional.Logging.Tests/
│   ├── DarkPeak.Functional.OpenTelemetry.Tests/
│   ├── DarkPeak.Functional.Redis.Tests/
│   ├── DarkPeak.Functional.Dapper.Tests/
│   ├── DarkPeak.Functional.EntityFramework.Tests/
│   ├── DarkPeak.Functional.Mediator.Tests/
│   ├── DarkPeak.Functional.DependencyInjection.Tests/
│   ├── DarkPeak.Functional.Storage.Tests/ # Local store, shared logic and the cross-process cases
│   ├── DarkPeak.Functional.Storage.Tests.Worker/ # Helper executable the cross-process tests start (not in the solution)
│   ├── DarkPeak.Functional.Storage.AzureBlobs.Tests/
│   ├── DarkPeak.Functional.Storage.S3.Tests/
│   ├── DarkPeak.Functional.Messaging.Tests/ # Runtime tests against the in-memory transport
│   ├── DarkPeak.Functional.Messaging.<Package>.Tests/ # One per messaging package
│   ├── Shared/Storage/             # The provider contract suite, linked into every storage test project
│   ├── Messaging.Contracts/        # Reusable transport and outbox-store contract suites, linked into each provider's tests
│   └── DarkPeak.Functional.Skill.Tests/
└── docs/                           # DocFX API documentation
```

### Package Dependencies

- **DarkPeak.Functional** — Depends only on `System.Threading.RateLimiting` (7.0.0, the first stable release, no transitive packages on net11.0). It is not in `Microsoft.NETCore.App`; do not require the ASP.NET shared framework in core.
- **DarkPeak.Functional.DependencyInjection** — Depends on `DarkPeak.Functional` and `Microsoft.Extensions.Options.ConfigurationExtensions` 11.x. Registers named singleton policies as keyed services, validates their settings at host startup, binds configuration and registers explicit memoized delegates. Do not add proxy-based method interception.
- **DarkPeak.Functional.Http** — Depends on `DarkPeak.Functional` and `Microsoft.Extensions.Http` 11.x. Provides `HttpClientExtensions` for wrapping `HttpClient` operations in `Result<T, Error>` and typed clients with named retry/circuit breaker policies.
- **DarkPeak.Functional.AspNet** — Depends on `DarkPeak.Functional`. References `Microsoft.AspNetCore.App` shared framework. Provides `ToIResult()`, `ToCreatedResult()`, `ToNoContentResult()`, and `ToProblemDetails()` extensions.
- **DarkPeak.Functional.Redis** — Depends on `DarkPeak.Functional`, `StackExchange.Redis`, and Options/configuration extensions 11.x. Provides `RedisCacheProvider<TKey, TValue>` implementing `ICacheProvider<TKey, TValue>` for distributed caching with `Memoize` and `MemoizeResult`; `AddFunctionalRedisCache` registers the shared connection and open-generic providers. Supports key prefixes, configurable JSON serialization, and a default TTL.
- **DarkPeak.Functional.HealthChecks** — Depends on `DarkPeak.Functional`, `DarkPeak.Functional.DependencyInjection`, and `Microsoft.Extensions.Diagnostics.HealthChecks`. Provides `IHealthCheck` implementations for circuit breakers and cache providers, including an aggregate check for named breakers, with fluent `IHealthChecksBuilder` extension methods for registration. Supports tags for liveness/readiness separation.
- **DarkPeak.Functional.Logging** — Depends on `DarkPeak.Functional` only; `Microsoft.Extensions.Logging.Abstractions` comes from the .NET 11 shared framework, so it is not referenced as a package. Provides `ILogger` helpers for `Result`, `Option` and `Validation` and `WithLogging` for the resilience policies, with no concrete logger.
- **DarkPeak.Functional.Dapper** — Depends on `DarkPeak.Functional` and `Dapper`. Wraps Dapper query and execute methods in `Result<T, Error>` with typed `DatabaseError` mapping and functional transaction support via `ExecuteInTransactionAsync`.
- **DarkPeak.Functional.EntityFramework** — Depends on `DarkPeak.Functional` and `Microsoft.EntityFrameworkCore`. Wraps EF Core `DbContext` query and save operations in `Result<T, Error>` with typed error mapping (`EntityFrameworkError`, `ConcurrencyError`, `SaveChangesError`) and functional transaction support.
- **DarkPeak.Functional.Mediator** — Depends on `DarkPeak.Functional` and `Mediator.Abstractions` (`Microsoft.Extensions.DependencyInjection.Abstractions` comes from the .NET 11 shared framework, so it is not referenced as a package). Provides convenience interfaces (`IResultCommand<T>`, `IResultQuery<T>`, `IResultRequest<T>`), pipeline behaviors (`ResultValidationBehavior`, `ResultExceptionHandler`, `ResultTelemetryBehavior`), and `ISender` extensions for using `Result<T, Error>` with the source-generated Mediator library.

- **DarkPeak.Functional.Storage** — Depends on `DarkPeak.Functional` only (`System.IO.Pipelines` and `Microsoft.Extensions.DependencyInjection.Abstractions` come from the .NET 11 shared framework). Contains the `IObjectStore` contract and the native local file system store. **DarkPeak.Functional.Storage.AzureBlobs** adds `Azure.Storage.Blobs` and **DarkPeak.Functional.Storage.S3** adds `AWSSDK.S3` (floor 4.0.18.3, the first release that sends `encoding-type=url` in lower case and needs an `AWSSDK.Core` without GHSA-9cvc-h2w8-phrp; do not raise it without a reason). Each SDK stays in its own package, so consumers of one provider take no dependency on the others.

- **DarkPeak.Functional.OpenTelemetry** — Depends on `DarkPeak.Functional` and `OpenTelemetry.Api.ProviderBuilderExtensions` (the OpenTelemetry API, not the SDK). Provides `WithDarkPeakFunctional()` and `AddDarkPeakFunctional()` extensions that subscribe OpenTelemetry builders to the core meter and activity source. It is the only package that may reference OpenTelemetry.
- **DarkPeak.Functional.Messaging.\*** — Ten packages with one dependency direction: every package references `Messaging.Abstractions` (which references core), and `Messaging.Abstractions` references nothing else. Providers (`RabbitMQ`, `AzureServiceBus`, `Kafka`, `AmazonSqs`), `HealthChecks` and `AspNet` reference Abstractions only, never the runtime; the runtime `Messaging` references Abstractions and `DarkPeak.Functional.DependencyInjection` for named composite policy resolution; the stores reference Abstractions and the `Dapper` or `EntityFramework` package they build on. Nothing in core, `Dapper`, `EntityFramework`, `Mediator` or `AspNet` references messaging. SDK floors: `RabbitMQ.Client` 7.0.0, `Azure.Messaging.ServiceBus` 7.17.3, `Confluent.Kafka` 2.5.0 (native `librdkafka`), `AWSSDK.SQS` 4.1.0, each the oldest release without an applicable GitHub advisory (the Service Bus floor is raised from 7.17.1 to 7.17.3, the first release that understands `UseDevelopmentEmulator=true`, so the emulator contract runs on the floor itself); Dependabot ignores their minor and patch updates, so raise a floor deliberately. See "Messaging".

All packages are versioned together and released simultaneously via the manual Release workflow.

### Core Types (DarkPeak.Functional)

- **`Option<T>`** — Represents a value that may or may not exist (alternative to null). Implementations: `Some<T>`, `None<T>`
- **`Result<T, TError>`** — Represents an operation that can succeed with a value or fail with a typed error. Implementations: `Success<T, TError>`, `Failure<T, TError>`
- **`Either<TLeft, TRight>`** — Represents a value that can be one of two types (both valid states, not success/failure). Implementations: `Left<TLeft, TRight>`, `Right<TLeft, TRight>`
- **`Validation<T, TError>`** — Accumulates multiple errors instead of short-circuiting. Implementations: `Valid<T, TError>`, `Invalid<T, TError>`
- **`Error`** — Abstract base record for typed errors with subtypes: `ValidationError`, `NotFoundError`, `UnauthorizedError`, `ForbiddenError`, `ConflictError`, `ExternalServiceError`, `BadRequestError`, `InternalError`, `TimeoutError`, `BulkheadRejectedError`, `RateLimitError`, `UnrecognizedError`. `Error` stays open (not `closed`) so other packages and consumers can derive their own errors. `Error.Metadata` (`IReadOnlyDictionary<string, object>?`) and `ValidationError.Errors` (`IReadOnlyDictionary<string, string[]>?`) are read-only, and each error owns a snapshot taken in the `init` accessor by the internal `ErrorDictionaries` (a `ReadOnlyDictionary` for metadata; for field errors a wrapper that copies each `string[]` on the way in and on every read). The snapshot keeps a source `Dictionary`'s comparer, `with` shares it, and metadata values are not cloned. `UnrecognizedError.AdditionalProperties` (`IReadOnlyDictionary<string, JsonElement>?`, `[JsonExtensionData]`) gets the same snapshot with each `JsonElement` cloned. System.Text.Json assigns an empty dictionary and then fills it through the getter, so `IJsonOnDeserializing` sets a private `_reading` flag that lets `init` keep STJ's dictionary until `IJsonOnDeserialized` snapshots it; a private copy constructor keeps `with` from inheriting the flag. Keep the attribute on the public property: source generation in a consumer's assembly cannot reach a private extension-data property and silently drops the values. Never expose a mutable `Dictionary` or an aliased array on an error. `ErrorShould` proves mutation does not compile with `SnippetCompiler` and that neither the source nor a returned collection can change an error.
- **`RetryPolicy`** — Configurable retry with backoff strategies (None, Constant, Linear, Exponential). Entry point: `Retry.WithMaxAttempts()`. `OnRetry` has two overloads, `(attempt, error)` and `(attempt, error, delay)`.
- **`CircuitBreakerPolicy`** — Circuit breaker that tracks consecutive failures and transitions between Closed, Open, and HalfOpen states to prevent cascading failures. Entry point: `CircuitBreaker.WithFailureThreshold()`. Uses a shared `CircuitBreakerStateTracker` for mutable state with `Lock`-based thread safety. Exposes current state via `GetSnapshot()`. Half-open admits exactly one probe (`ProbeInFlight`, cleared by the probe's outcome or exception, including a throwing `BreakPredicate`) and rejects concurrent calls with `CircuitBreakerOpenError`. Every admission carries the tracker's `Generation` (incremented by each transition), and only calls whose generation is still current record an outcome, so a stale call admitted while closed cannot close, reopen or count against a later state. An internal `Clock` (`TimeProvider`) lets tests drive the reset timeout with `FakeTimeProvider`.
- **`CircuitBreakerSnapshot`** — Point-in-time read-only snapshot of circuit breaker state: `State`, `ConsecutiveFailures`, `LastFailureTime`, `ResetTimeout`.
- **`CircuitBreakerOpenError`** — Error returned when the circuit is open, with a `RetryAfter` property indicating time until half-open, or while a half-open probe is in flight (`RetryAfter` null).
- **`TimeoutPolicy`** — Wraps async operations and returns `TimeoutError` if the configured duration is exceeded. Entry point: `TimeoutPolicy.Create()`. Fluent API: `WithTimeout()`, `WithTimeoutError()`.
- **`BulkheadPolicy`** — Limits concurrent operations with optional queue to prevent resource exhaustion. Entry point: `Bulkhead.WithMaxConcurrency()`. Fluent API: `WithMaxQueueSize()`, `OnRejected()` (parameterless, or receiving the `BulkheadRejectedError`). Rejects with `BulkheadRejectedError` when full. Caller cancellation (a token already cancelled, or cancelled while queued) throws `OperationCanceledException` and is never a rejection: no hook, log or rejection metric. Queued callers wait in a `LinkedList` of `TaskCompletionSource` created with `RunContinuationsAsynchronously`; cancellation removes its waiter under the lock, and `Release` hands its slot to the first waiter under the lock (the count never drops, so a new arrival cannot take it) and completes it after leaving the lock, so the next operation never runs inline on the releasing caller's stack.
- **`RateLimitPolicy`** — `RateLimit.WithFixedWindow`, `WithSlidingWindow` or `WithTokenBucket` returns an immutable `RateLimitPolicyBuilder`. Add FIFO `WithQueueing` and additive `OnRejected` hooks before `Build()`. Reuse one disposable policy per quota. `Execute` never waits; `ExecuteAsync` can queue. Both use `Result<T, Error>` only. A denial or queue timeout yields `RateLimitError` (`rateLimit`, optional `RetryAfter`). Cancellation propagates, disposal wakes waiters without rejections and spent permits are never refunded. Tests control admission and the queue deadline via the internal limiter and `TimeProvider` constructor.
- **`ResiliencePolicy<TError>`** — Fixed order: Timeout → Retry → optional per-attempt Timeout → RateLimit → CircuitBreaker → Bulkhead. Use `ResiliencePolicy.Create<Error>()`, `WithTimeout()`, `WithRetry()`, `WithRateLimit(policy)`, `WithCircuitBreaker()`, `WithBulkhead()`, then `.Build()`. Every `With*` method is an extension on `ResiliencePolicyBuilder<Error>` only, and the builder stores each policy as an `IAttemptPolicy<TError>` without a cast, so a narrower `TError` cannot add a policy that creates its own error. Filter out local denials with `WithRetryWhen`.
- **Policies that create errors are `Error`-only** — `TimeoutPolicy`, `CircuitBreakerPolicy`, `BulkheadPolicy`, `RateLimitPolicy` and the composite run `Result<T, Error>` operations and never cast an `Error` to a generic `TError`; callers widen narrower errors with `MapError`. `RetryPolicy` creates no errors, so it stays generic over `TError`. Where a plain-value overload (`Func<CancellationToken, Task<T>>`) exists, a hidden `[Obsolete(error: true)]` overload over `Result<T, TError>` stops a narrower `Result` from binding to it as a value (`NarrowErrorGuard`). `PolicyErrorTypeShould` compiles snippets with Roslyn (`SnippetCompiler`) to prove both.
- **Policy hooks are additive** — `OnRetry`, `OnStateChange` and `OnRejected` (on the policies and on the `ResiliencePolicy` builders) combine delegates, so each call adds a callback that runs in registration order rather than replacing the previous one. Keep new hooks additive so integration packages such as Logging never overwrite a user's callback.
- **`FunctionalTelemetry`** — Public name constants (`MeterName`, `ActivitySourceName`, both `"DarkPeak.Functional"`) for the OpenTelemetry-compatible instrumentation built into the core library. Instrumentation uses only the BCL `System.Diagnostics.Metrics` and `System.Diagnostics` APIs, so core has no OpenTelemetry package reference; the thin `DarkPeak.Functional.OpenTelemetry` package only subscribes OpenTelemetry builders to these names. See "Telemetry" below.
- **`Memoize`** — Function caching with TTL, LRU eviction, and pluggable distributed cache via `ICacheProvider<TKey, TValue>`. `MemoizeOptions.WithName` names the cache and `OnCacheEvent` adds an additive `Action<CacheEvent>` handler (`CacheEventKind`: `MemoryHit`, `ProviderHit`, `Miss`, `Expiration`, `Eviction`). Handlers are raised after the cache lock is released: `MemoizeCache` records what happened in a `CacheOutcome` while locked and reports it afterwards.
- **`MemoizeResult`** — Function caching for `Result<T, TError>`-returning functions that only caches successful results. Failed results are shared with the callers waiting for that load but not cached, so subsequent calls retry the computation. Entry point: `MemoizeResult.Func()` / `MemoizeResult.FuncAsync()`
- **Single-flight per key** — Every keyed memoizer (`Memoize.Func`/`FuncAsync` with or without options or a provider, and both `MemoizeResult` methods) is built by `MemoizeCache.CreateSync` or `CreateAsync`, and a miss runs one load (provider read, function, store) per key per delegate: `SyncSingleFlight` (a `ConcurrentDictionary` of `Lazy<TResult>`) for sync, `SingleFlight` (a locked `Dictionary` of tasks, never awaited under a lock) for async. Joined callers share the value, exception or cancellation (async: the same token, so every caller's task is `Canceled`) and report `MemoryHit`. Each attempt removes its own entry before publishing its outcome, and the load re-checks memory first (`TryGetFromMemory`), so a failure or cancellation is never cached and a later caller never recomputes a value that was just stored. The cache lock guards only the in-memory lookup and `Store`; the function and the provider run outside it and must support concurrent calls for distinct keys. Only completed values are stored, so the TTL starts at `Store` and pending loads take no LRU slot. Without `WithMaxSize`, `WithExpiration` or a provider the memory layer is a lock-free `ConcurrentDictionary`. The zero-argument `Memoize.Func` swaps in a new `Lazy` when an attempt throws, so it retries too and keeps its first successful value. Do not reintroduce caching of `Lazy<Task>` or of in-flight work.
- **`Unit`** — Valueless type representing a successful operation with no return value. Located in the core `DarkPeak.Functional` namespace.
- **`IFailable<TSelf, TError>`** — Public interface implemented (explicitly) by `Result<T, TError>`: `static abstract TSelf Fail(TError)` and `bool TryGetError(out TError)`, which never throws. It lets generic code, such as the Mediator behaviors, be written for every `Result<T, Error>` without knowing `T`, using a `TResponse : IFailable<TResponse, Error>` constraint that needs no cast or reflection. Only `Result` implements it; do not add members that can throw.

### JSON Serialization (`DarkPeak.Functional.Json`)

`Option`, `Result`, `Either`, `Validation` and the core errors serialize with `System.Text.Json` with no registration, using one wire shape: a `$type` discriminator plus `value`, `error` or `errors` (for example `{"$type":"success","value":1}`, `{"$type":"none"}`). Discriminators are explicit, stable strings that must never change; never derive them from CLR type names.

- **Result, Either, Validation** use built-in polymorphism: `[JsonPolymorphic(TypeClassifier = typeof(CaseTypeClassifier))]` plus open-generic `[JsonDerivedType(typeof(Success<,>), "success")]` on the closed base. Computed `Is*` properties carry `[JsonIgnore]` on the base **and** on each override (STJ does not inherit it). Case values use `[property: JsonRequired, JsonIgnore(Condition = Never)]`; `Failure` and `Invalid` implement `IJsonOnDeserialized` to reject null errors.
- **Option** needs converters because it is an `IEnumerable<T>`: `[JsonConverter(typeof(OptionJsonConverter<>))]` on `Option<T>`, plus `SomeJsonConverter<>` / `NoneJsonConverter<>` on the cases. Open-generic converter attributes keep it AOT-friendly; converters read nested values via `options.GetTypeInfo(typeof(T))`, never `MakeGenericType`. Because a converter handles Option, source-generated contexts must list `T` explicitly.
- **`CompactOptionJsonConverter<T>`** / **`CompactOptionJsonConverterFactory`** — opt-in value-or-null form for Option; lossy (`Some(null)` reads back as `None`).
- **`Error`** — `[JsonPolymorphic(TypeClassifier = typeof(ErrorTypeClassifier))]` with a `[JsonDerivedType]` per core error (discriminator = type name without `Error`, camelCase). Adding a core error type means adding its attribute here. Unknown or missing discriminators read as `UnrecognizedError` (keeps `Message`, `Code`, `Metadata`, other properties in `AdditionalProperties`); writing an unregistered error throws `NotSupportedException`.
- **`JsonSerializerOptions.AddErrorType<TError>(discriminator)`** — registers non-core errors via a resolver modifier on `Error` and every non-sealed base between `Error` and `TError`. Integration packages expose `AddHttpErrorTypes()`, `AddDapperErrorTypes()` and `AddEntityFrameworkErrorTypes()`; a new integration error type must be added to its package's method.
- Malformed payloads always throw `JsonException`. Serializing a variable typed as a case record (`Success<,>`) omits `$type`; serialize via the base type.

### Dapper Extensions (DarkPeak.Functional.Dapper)

- **`DbConnectionExtensions`** — Extension methods on `DbConnection` that wrap Dapper operations in `Result<T, Error>`:
  - `QueryResultAsync<T>()` — Query multiple rows
  - `QuerySingleResultAsync<T>()` — Query exactly one row (fails on empty or multiple)
  - `QuerySingleOrDefaultResultAsync<T>()` — Query zero or one row, returns `Result<Option<T>, Error>`
  - `QueryFirstResultAsync<T>()` — Query the first row (fails on empty)
  - `QueryFirstOrDefaultResultAsync<T>()` — Query the first row or none, returns `Result<Option<T>, Error>`
  - `ExecuteResultAsync()` — Execute a command, returns `Result<int, Error>` (rows affected)
  - `ExecuteScalarResultAsync<T>()` — Execute scalar query
  - Every method takes an optional `CancellationToken` last and passes it to Dapper in a `CommandDefinition`. An `OperationCanceledException` thrown while the token is cancelled propagates (the same rule as Mediator and the bulkhead); every other exception, including an `OperationCanceledException` with an uncancelled token, becomes a `DatabaseError`.
- **`DbConnectionTransactionExtensions`** — Functional transaction support:
  - `ExecuteInTransactionAsync<T>()` — Executes a delegate within a transaction; commits on `Success`, rolls back on `Failure` or exception. Accepts `IsolationLevel` (defaults to `ReadCommitted`) and a `CancellationToken`, used to open the connection, begin the transaction and check before the commit (the commit and the rollback themselves run with `CancellationToken.None`). Auto-opens the connection if closed and leaves it open. Opening and beginning are inside the error handling: their failures return `Failure(DatabaseError)` without running the delegate or rolling back. Caller cancellation rolls back and rethrows; if the rollback or the transaction's disposal then fails, it throws a new `OperationCanceledException` with the caller's token and the cleanup exception as `InnerException`, so cleanup never replaces caller cancellation.
  - `ExecuteInTransactionAsync()` — Unit-returning overload for side-effecting operations.
- **`DatabaseError`** — Sealed record extending `Error` with `SqlState` and `ErrorNumber` properties for provider-agnostic database error info.
- **`DatabaseExceptionMapper`** — Internal helper mapping `DbException` → `DatabaseError` (preserving `SqlState`/`ErrorCode`), `TimeoutException` → `DatabaseError` with code `"TIMEOUT"`.
- **`DapperJsonSerializerOptionsExtensions.AddDapperErrorTypes()`** — Registers `DatabaseError` (`database`) for JSON.
- **Tests** — The Postgres-backed classes need Docker. `DbConnectionCancellationShould` and `DbConnectionTransactionSetupShould` (injected open, begin and cleanup failures) use in-memory `Microsoft.Data.Sqlite`, so they run anywhere: `dotnet test --project tests/DarkPeak.Functional.Dapper.Tests -- --treenode-filter "/*/*/DbConnection*Should/*"`.

### Entity Framework Core Extensions (DarkPeak.Functional.EntityFramework)

- **`DbContextExtensions`** — Extension methods wrapping EF Core operations in `Result<T, Error>`:
  - `SaveChangesResultAsync()` — Save changes, returns `Result<int, Error>`
  - `FindResultAsync<T>()` — Find by primary key, returns `Result<Option<T>, Error>`
  - `FirstOrDefaultResultAsync<T>()` — Extension on `IQueryable<T>`, returns `Result<Option<T>, Error>`
  - `SingleOrDefaultResultAsync<T>()` — Extension on `IQueryable<T>`, returns `Result<Option<T>, Error>`
  - `FirstResultAsync<T>()` — Extension on `IQueryable<T>`, fails on empty
  - `SingleResultAsync<T>()` — Extension on `IQueryable<T>`, fails on empty or multiple
  - `ToListResultAsync<T>()` — Materialize query to `Result<List<T>, Error>`
  - `CountResultAsync<T>()` — Count query results
  - `AnyResultAsync<T>()` — Check if any results exist
- **`DbContextTransactionExtensions`** — Functional transaction support:
  - `ExecuteInTransactionAsync<T>()` — Executes a delegate within an EF Core transaction; commits on `Success`, rolls back on `Failure` or exception. Caller must call `SaveChangesAsync` within the delegate. The `CancellationToken` begins the transaction and is checked before the commit; the commit and the rollback run with `CancellationToken.None`. A failure to begin returns a mapped `Failure` without running the delegate. Caller cancellation rolls back and rethrows (also when the delegate succeeds after cancellation), and a failed rollback or disposal becomes the `InnerException` of a new `OperationCanceledException` carrying the caller's token, as in Dapper.
  - `ExecuteInTransactionAsync()` — Unit-returning overload.
- **Error types**:
  - `EntityFrameworkError` — Base record for EF Core errors
  - `ConcurrencyError` — Wraps `DbUpdateConcurrencyException`, includes `ConflictingEntries` (entity type names)
  - `SaveChangesError` — Wraps `DbUpdateException`, includes `SqlState` and `AffectedEntries`
- **Exception mapping**: an `OperationCanceledException` while the caller's token is cancelled (`EfExceptionMapper.IsCallerCancellation`) is never mapped; it propagates from every method. Otherwise `DbUpdateConcurrencyException` → `ConcurrencyError`, `DbUpdateException` → `SaveChangesError`, `OperationCanceledException` or `TimeoutException` → the core `TimeoutError` (code `"TIMEOUT"`, not an `EntityFrameworkError`), other → `EntityFrameworkError` (code `"UNKNOWN"`)
- **Tests** — The Postgres-backed classes need Docker. `DbContextCancellationShould` uses in-memory SQLite with command and transaction interceptors, so it runs anywhere: `dotnet test --project tests/DarkPeak.Functional.EntityFramework.Tests -- --treenode-filter "/*/*/DbContextCancellationShould/*"`.
- **`EntityFrameworkJsonSerializerOptionsExtensions.AddEntityFrameworkErrorTypes()`** — Registers `EntityFrameworkError` (`entityFramework`), `ConcurrencyError` (`concurrency`) and `SaveChangesError` (`saveChanges`) for JSON.

### Mediator Integration (DarkPeak.Functional.Mediator)

Integrates with the [Mediator](https://github.com/martinothamar/Mediator) source-generated library for CQRS patterns.

- **Convenience interfaces** — Eliminate verbose `Result<T, Error>` generic arguments:
  - `IResultCommand<T>` — Command returning `Result<T, Error>`. `IResultCommand` returns `Result<Unit, Error>`.
  - `IResultQuery<T>` — Query returning `Result<T, Error>`
  - `IResultRequest<T>` — Request returning `Result<T, Error>`. `IResultRequest` returns `Result<Unit, Error>`.
- **`IValidate`** — Self-validating message interface with `bool IsValid(out ValidationError? error)`. Implement on commands/queries to enable automatic validation.
- **`ResultValidationBehavior<TMessage, TResponse>`** — `IPipelineBehavior` that short-circuits invalid messages (those implementing `IValidate`) with a `Failure` containing the `ValidationError`.
- **`ResultExceptionHandler<TMessage, TResponse>`** — `MessageExceptionHandler` that catches unhandled exceptions and converts them to `Failure` with `InternalError`. The caller's cancellation is the exception: an `OperationCanceledException` thrown while the request's token is cancelled is returned as not handled, so it propagates (and an outer telemetry behavior records it as cancelled). An `OperationCanceledException` with an uncancelled token is still converted.
- **`ResultTelemetryBehavior<TMessage, TResponse>`** — `IPipelineBehavior` registered by `AddDarkPeakMediatorTelemetry()` (before `AddDarkPeakMediatorBehaviors()` so it is outermost). Records a `mediator.request` span (tag `darkpeak.functional.mediator.message.type`), the `darkpeak.functional.mediator.request.duration` histogram and logs with its own `[LoggerMessage]` IDs 101 to 105 under the category `DarkPeak.Functional.Mediator` (Mediator must not reference the Logging package, so it has its own). Both the span and the histogram omit `error.type` on success and carry the `Error` subtype from `IFailable.TryGetError` on failure. For other exceptions, telemetry sees `Failure(InternalError)` without a stack trace when the exception handler is inside it, or records the exception type and rethrows when it is outside or absent. In either order, caller cancellation tags both signals with `error.type` = `OperationCanceledException`, leaves the span status unset, logs Debug 105 and propagates unchanged. Mediator has its own `ActivitySource` and `Meter` with the shared `DarkPeak.Functional` names, and `Handle` returns `next` directly when nothing listens and no logger is enabled at Warning.
- **Open generics over the whole response** — `TResponse` is constrained to `IFailable<TResponse, Error>`, which only `Result<T, Error>` satisfies, so `AddDarkPeakMediatorBehaviors()` closes the behaviors for every Result-returning message and the container skips all other messages (a constraint violation is skipped when resolving `IEnumerable<IPipelineBehavior<,>>`). Do not make a behavior generic over the success type `T`: a container cannot close `IPipelineBehavior<TMessage, Result<T, Error>>` from `IPipelineBehavior<,>`. Test behaviors through a real `ServiceCollection`, `AddMediator()` and `ISender` (see `MediatorPipelineShould` and `TelemetryRegistrationShould`), not only by calling `Handle`.
- **`SenderExtensions`** — Typed `SendResult()` extension methods on `ISender` for `IResultCommand<T>`, `IResultCommand`, `IResultQuery<T>`, `IResultRequest<T>`, and `IResultRequest`.
- **`ServiceCollectionExtensions`** — `AddDarkPeakMediatorBehaviors()` registers both pipeline behaviors in recommended order: exception handler (outermost) → validation (innermost). `AddDarkPeakMediatorTelemetry()` registers the telemetry behavior; call it first so it is outermost. Both keep their signatures.

### Object Storage (DarkPeak.Functional.Storage, .Storage.AzureBlobs, .Storage.S3)

One small key-based contract for whole objects, with streaming reads and writes, implemented natively for a local directory, Azure Blob Storage and Amazon S3. It is deliberately not a POSIX file system: no append, in-place update, rename, locking or directories, because the three backends share no portable semantics for them. Public docs are `docs/articles/storage.md`; the skill reference is `references/storage.md`.

- **`IObjectStore`** — Five operations, all `Result<_, Error>`: `PutAsync(key, stream, mode, contentLength?, ct)`, `OpenReadAsync`, `FindAsync` (`Result<Option<ObjectInfo>, Error>`, a missing key is `None`), `DeleteAsync` (idempotent) and `ListAsync` (`IAsyncEnumerable<Result<ObjectInfo, Error>>`, recursive, unordered, paging hidden). `ObjectStoreExtensions` adds `ReadAsync(key, consumer, ct)` (always disposes) and `WriteAsync(key, mode, callback, ct)` (write-only stream; nothing is published if the callback throws).
- **`StorageKey` / `StoragePrefix`** — `Parse` returns `Result<_, Error>` and validates syntax only (1 to 1,024 UTF-8 bytes, NFC, no empty segment, `.`, `..`, control or `\ : * ? " < > |`, no trailing `.` or space, no Windows device name). Provider budgets (base prefix, Azure segment limits, local path length) are checked on use and fail with a `ValidationError` coded `key_budget_exceeded`, never by rewriting a key. A prefix aligns on whole segments.
- **`WriteMode`** has no default. `CreateOnly` is atomic (`If-None-Match: *` on Azure and S3, a no-replace move or hard link locally) or fails with `StorageError` code `create_only_unsupported`; there is never a check-then-overwrite fallback. A failed write publishes no partial object, but after a failed or cancelled cloud write the key may hold a complete object from that attempt (its acknowledgement can be lost), so only reads are retried.
- **Errors** — `NotFoundError` (`ResourceType` `object`, or `container`/`bucket`/`directory`), `ConflictError`, `ForbiddenError`/`UnauthorizedError`, `ValidationError` for bad keys and lengths (`key_budget_exceeded`, `content_length_mismatch`, `unrepresentable_key`, S3 `content_too_large`), `TimeoutError` for a request to the service that timed out (it is not a `StorageError`, so retry predicates name both) and `StorageError` (`Provider`, `IsTransient`; names `local`, `azure-blob`, `s3`; JSON discriminator `storage` via `AddStorageErrorTypes()`). Provider codes such as `SnapshotsPresent` go in `Error.Code`; `Error.Metadata` is read-only. Caller cancellation (the caller's token is cancelled) throws `OperationCanceledException`. Exceptions from the caller's own callback or source stream propagate unchanged and are never turned into a `Failure`, including an `OperationCanceledException` the source throws by itself while the caller's token is live; `UploadSource` is given the caller's token to tell the two apart, and `ThrowIfSourceFailed` runs before any provider maps an SDK exception, so such an exception is never mistaken for a network timeout. A read that fails after it opened throws `StorageStreamException` from the stream.
- **Streaming** — `StreamingWrite` runs the `WriteAsync` callback against a bounded pipe, in 64 KiB chunks, so a single large write cannot exceed the memory bound; a callback's own `OperationCanceledException` is not mistaken for the store abandoning the write. `UploadSource` reads a `PutAsync` stream from its current position without rewinding or disposing it; non-seekable input is buffered in bounded pieces. `StorageReadStream` turns provider exceptions into `StorageStreamException`.
- **Listing** never skips silently: an entry that cannot be a key (bad name, zero-length folder marker, link) is a non-terminal `Failure` and listing continues; `FolderMarkerHandling.Ignore` skips only folder markers. A service failure ends the stream as its last element.
- **DI** — `AddObjectStore(serviceKey, provider, factory)` registers a keyed singleton wrapped by `WithTelemetry`; each provider has `AddLocalObjectStore(serviceKey, configure)`, `AddAzureBlobObjectStore(serviceKey, containerFactory, configure?)` (the caller owns the `BlobContainerClient`) and `AddS3ObjectStore(serviceKey, configure)` (`options.Client` or an unkeyed `IAmazonS3`; the caller owns it). A store never creates, disposes or deletes a client, container or bucket.
- **Telemetry** — `TelemetryObjectStore` (`WithTelemetry`) starts a `storage.<operation>` span (tags `darkpeak.functional.storage.operation`, `darkpeak.functional.storage.provider`) and records `darkpeak.functional.storage.operation.duration`, `darkpeak.functional.storage.transferred` and `darkpeak.functional.storage.list.ignored` on the shared `DarkPeak.Functional` meter and source. Keys and content are never recorded. S3 also counts multipart aborts that failed (`darkpeak.functional.storage.multipart.abort.failures`, span event `storage.multipart_abort_failed`).
- **`LocalObjectStore`** (namespace `DarkPeak.Functional.Storage.Local`) — Objects live in `<root>/objects` and uploads are staged in `<root>/staging` on the same volume, then published atomically. Create-only is `File.Move` without overwrite on Windows and `File.CreateHardLink` on Unix (a probe on the first create-only write maps an unsupported file system to `create_only_unsupported`); replace is `File.Replace` or `File.Move`. `objects` and `staging` must be real directories on one volume (a symbolic link or junction there is refused; a mount point or bind mount cannot be detected, so one volume is a requirement of a trusted deployment, because a cross-volume move copies), links below `objects` are never followed, and a key that is a whole-segment prefix of another is a `ConflictError`. Windows needs retries for delete-pending and in-flight replace races (`IsTransientOnWindows`, `PublishAttempts`). The internal `HardLinkPublish` switch runs the Unix publish path on Windows for tests. A killed writer leaves only a staging file, swept after `StaleStagingAge`. `OpenRead` takes its metadata from the opened handle.
- **`AzureBlobObjectStore`** — An object that fits in one block (up to and including `BlockSize`, 8 MiB) is a single Put Blob, declared length or not (unknown-length input is read up to one block plus one byte to tell); a larger one stages blocks and commits with `If-None-Match: *` on Put Block List only. Memory is on the order of `BlockSize` × (`MaxConcurrency` + 1) plus a pooled first-block buffer: a budget, not a hard ceiling. Deleting a blob with snapshots is a `ConflictError` coded `SnapshotsPresent`; history is never deleted silently. Hierarchical-namespace accounts are untested.
- **`S3ObjectStore`** — A single bounded `PutObject` for unknown length within one part, otherwise multipart with `If-None-Match: *` on `CompleteMultipartUpload`. A known length needing more than 10,000 parts gets larger parts (up to 1 GiB); unknown length is limited to 10,000 × `PartSize`; `MaximumObjectSizeBytes` (10,000 GiB) is the store's cap, not the AWS quota. Buffers come from the array pool and round up to a power of two, an unknown-length first part grows by doubling (old and new overlap briefly) and one byte is read ahead, so `PartSize` is a unit to budget, not a hard ceiling. An ambiguous `HEAD` 404 triggers one exact-prefix `ListObjectsV2` (`MaxKeys` 1) to tell a missing bucket (`NotFoundError`, `ResourceType` `bucket`) from a missing key; a denied listing is an error, never "not found". A failed abort of a multipart upload is counted and recommends an `AbortIncompleteMultipartUpload` lifecycle rule.
- **Tests** — The provider contract suite lives in `tests/Shared/Storage` (`ObjectStoreContract`, `StorageContractProfile`, `ContractStreams`, `StorageParity`) and is linked into every storage test project; each provider subclasses it with `[InheritsTests]`. Local runs everywhere against a temporary root, including the Unix publish path on Windows and the cross-process race and killed-writer tests, which start `DarkPeak.Functional.Storage.Tests.Worker` through the `dotnet` host. Fixtures that need a service are skipped, never passed, when their variable is missing (so the workflows read the TRX with `.github/scripts/Assert-TestResults.ps1` instead of trusting an exit code or a console line): Azurite via `DARKPEAK_AZURITE_BLOB_CONNECTION_STRING`, an S3-compatible emulator via `DARKPEAK_S3_EMULATOR_ENDPOINT` (with `DARKPEAK_S3_EMULATOR_PREFIX_CONFLICT=1` for a file-backed one; leave `DARKPEAK_S3_EMULATOR_WHEN_REQUIRED` unset). Real-cloud parity is opt-in: `DARKPEAK_STORAGE_PARITY=1` with `DARKPEAK_STORAGE_PARITY_RUN_ID`, `DARKPEAK_AZURE_BLOB_CONTAINER_URL` and/or `DARKPEAK_S3_PARITY_BUCKET` (optional `DARKPEAK_S3_PARITY_REGION`); it fails loudly when its inputs are missing and writes only under `parity/<run id>/`. The two S3 cases for a principal without `s3:ListBucket` also need `DARKPEAK_S3_PARITY_NOLIST_ACCESS_KEY`, `..._SECRET_KEY` and optionally `..._SESSION_TOKEN`, and are skipped without them. Use `-p:AwsSdkS3Version=4.0.18.3` to test the S3 floor.
- A new storage provider must pass the shared contract suite, set its own `StorageContractProfile`, keep its SDK out of the core package and be added to the skill (`references/storage.md`, `Storage.cs`, `SKILL.md` row).

### Redis Cache Provider (DarkPeak.Functional.Redis)

- **`RedisCacheProvider<TKey, TValue>`** — Implements `ICacheProvider<TKey, TValue>` backed by StackExchange.Redis `IDatabase`. Serializes values with `System.Text.Json`, converts keys to strings via `ToString()`. Supports optional key prefix for namespace isolation and custom `JsonSerializerOptions`. Constructor: `RedisCacheProvider(IDatabase database, string? keyPrefix = null, JsonSerializerOptions? jsonOptions = null)`.

### HTTP Client Extensions (DarkPeak.Functional.Http)

- **`HttpClientExtensions`** — Extension methods on `HttpClient` that wrap HTTP operations in `Result<T, Error>`:
  - `GetResultAsync<T>()` — GET with JSON deserialization
  - `PostResultAsync<T>()` — POST with JSON body
  - `PutResultAsync<T>()` — PUT with JSON body
  - `PatchResultAsync<T>()` — PATCH with JSON body
  - `DeleteResultAsync()` — DELETE returning `Result<Unit, Error>`
  - `DeleteResultAsync<T>()` — DELETE with JSON response body
  - `SendResultAsync<T>()` — Custom `HttpRequestMessage` with JSON response
  - `SendResultAsync()` — Custom `HttpRequestMessage` without response body
  - `GetStringResultAsync()` — GET returning `Result<string, Error>` for plain text/XML/HTML
  - `GetStreamResultAsync()` — GET returning `Result<Stream, Error>` with `ResponseHeadersRead` for streaming
  - `GetBytesResultAsync()` — GET returning `Result<byte[], Error>` for binary data
  - All methods above (except `SendResultAsync`) have an overload accepting `Action<HttpRequestMessage> configure` for per-request header/auth customization
  - Without `JsonSerializerOptions` every method writes and reads JSON with `JsonSerializerOptions.Web` (camelCase, case-insensitive), the BCL `ReadFromJsonAsync` defaults, through the private `WithDefaults` helper. Never fall back to `JsonSerializerOptions.Default`: it is case-sensitive, so camelCase APIs read as default-valued records
- **`HttpError`** — Error type for HTTP responses with `StatusCode`, `ReasonPhrase`, `ResponseBody`
- **`HttpRequestError`** — Error type for transport-level failures (network errors, timeouts)
- **Status code mapping**: 400→BadRequestError, 401→UnauthorizedError, 403→ForbiddenError, 404→NotFoundError, 409→ConflictError, 422→ValidationError, 5xx→ExternalServiceError, other (including remote 429)→HttpError
- **Error messages**: `Message` is the body, else (empty, whitespace or unreadable body) the reason phrase, else the standard status text, else `HTTP {code} with no response body or reason phrase.` (private `DescribeFailure`), so it is never blank. `HttpError.ResponseBody`, `HttpError.ReasonPhrase` and `ExternalServiceError.InnerMessage` stay raw.
- **`HttpJsonSerializerOptionsExtensions.AddHttpErrorTypes()`** — Registers `HttpError` (`http`) and `HttpRequestError` (`httpRequest`) for JSON.

### ASP.NET Integration (DarkPeak.Functional.AspNet)

- **`ResultExtensions`** — Extension methods for converting `Result<T, Error>` to ASP.NET `IResult`:
  - `ToIResult()` — Maps success to `200 OK`, errors to typed HTTP responses (`ExternalServiceError` → 502, `TimeoutError` → 504, `RateLimitError` → 429, `CircuitBreakerOpenError` and `BulkheadRejectedError` → 503, unmapped errors → 500; `ProblemDetailsExtensions` uses the same statuses)
  - `ToCreatedResult()` — Maps success to `201 Created` with location header
  - `ToNoContentResult()` — Maps success to `204 No Content`
  - Async overloads for all methods accepting `Task<Result<T, Error>>`
- **`ProblemDetailsExtensions`** — Extension methods for converting `Error` to RFC 9457 ProblemDetails:
  - `ToProblemDetails()` — Converts any `Error` to `ProblemDetails` with correct status code
  - `RateLimitError` maps to 429, and `CircuitBreakerOpenError` and `BulkheadRejectedError` to 503, in both paths. Only the executing `IResult` (the private `RetryAfterProblemResult`) sets `Retry-After`, for a nonnegative `RetryAfter` on a rate limit or open circuit, rounded up to seconds; the bulkhead error has no delay. Test these responses by executing the `IResult` against a `DefaultHttpContext`, not only by inspecting its type.
  - `ToValidationProblemDetails()` — Converts `ValidationError` to `HttpValidationProblemDetails` preserving field errors
  - Metadata and error codes are included in `ProblemDetails.Extensions`

### Health Check Integration (DarkPeak.Functional.HealthChecks)

- **`CircuitBreakerHealthCheck`** — `IHealthCheck` that monitors a `CircuitBreakerPolicy`. Maps Closed→Healthy, HalfOpen→Degraded, Open→Unhealthy. Includes `state`, `failureCount`, and `resetTime` in health check data.
- **`CacheProviderHealthCheck<TKey, TValue>`** — `IHealthCheck` that probes an `ICacheProvider<TKey, TValue>` by calling `GetAsync` with a sentinel key. Healthy if reachable, Unhealthy if it throws.
- **`CircuitBreakerSnapshot`** — Immutable record exposing circuit breaker state: `State`, `ConsecutiveFailures`, `LastFailureTime`, `ResetTimeout`. Obtained via `CircuitBreakerPolicy.GetSnapshot()`.
- **`HealthChecksBuilderExtensions`** — Fluent registration on `IHealthChecksBuilder`:
  - `AddCircuitBreakerHealthCheck(name, policy, tags?)` — Registers a circuit breaker health check
  - `AddCacheProviderHealthCheck<TKey, TValue>(name, cacheProvider, probeKey, tags?)` — Registers a cache health check that probes an `ICacheProvider` with `GetAsync`

### Logging Integration (DarkPeak.Functional.Logging)

- **`ResultLoggingExtensions`** / **`OptionLoggingExtensions`** / **`ValidationLoggingExtensions`** — `LogOnFailure`, `LogOnNone` and `LogOnInvalid` on the plain types and on their `Task` variants, each with and without a `LogLevel`. They log only when the case matches and the level is enabled, then return the original value. Defaults: `Warning` for failures and invalid, `Information` for none. The error is appended to the caller's message template as structured properties (`ErrorType`, `ErrorMessage`, `ErrorCode`, or `ErrorCount`/`Errors` for validations).
- **`PolicyLoggingExtensions`** — `WithLogging(logger)` on `RetryPolicy`, `CircuitBreakerPolicy`, `BulkheadPolicy`, their builders and `RateLimitPolicyBuilder`, using the additive hooks. Uses `[LoggerMessage]` source generation with event IDs 1 (`RetryAttemptFailed`), 2 (`CircuitBreakerStateChanged`), 3 (`BulkheadRejected`) and 10 (`RateLimitRejected`).
- **`PipelineLoggingExtensions`** — `WithLogging(logger)` on `Pipeline.IPipelineBuilder` and `Pipeline.IAsyncPipelineBuilder`, implemented as a private `IPipelineObserver` registered through `Observe`. Event IDs 4 (`PipelineStepStarted`, Debug), 5 (`PipelineStepSucceeded`, Debug) and 6 (`PipelineStepFailed`, Warning).
- **`MemoizeLoggingExtensions`** — `WithLogging(logger)` on `MemoizeOptions`, registered through `OnCacheEvent`. Event IDs 7 (`CacheHit`, Debug), 8 (`CacheMiss`, Debug) and 9 (`CacheEntryDropped`, Information). Cache keys and values are never logged. The overloads without a `configure` callback have no options, so they are not logged.

### Telemetry (core, `DarkPeak.Functional`)

- **`TelemetryHub`** (internal) — Owns the single `ActivitySource` and `Meter`, both named `DarkPeak.Functional`. Every instrumented feature uses it; do not create other sources or meters in core.
- **`PolicyTelemetry`** (internal) — Policies call `Start*` for a span (`retry`, `circuit_breaker`, `bulkhead`, `timeout`, `rate_limit`), `Record*` for measurements and `Complete`/`CompleteRetry` for the result. `darkpeak.functional.rate_limit.acquisitions` counts admission outcomes and `darkpeak.functional.rate_limit.queue.duration` measures pending waits in seconds, tagged by strategy and outcome, never client key.
- **`PipelineTelemetry`** (internal) — Wraps pipeline steps and whole pipelines with a `pipeline` span, a `pipeline.step` span per step, the `darkpeak.functional.pipeline.step.duration` histogram and `IPipelineObserver` notifications. Steps are composed twice at `Build()`, once plain and once measured, and each run picks one through `IsIdle` (no observer, no listener, histogram disabled), so an unobserved pipeline has no per-step cost. Start activities inside the async method, not before it, so `Activity.Current` is restored for the caller.
- **Instruments** — Counters `darkpeak.functional.retry.attempts` (tag `error.type`), `darkpeak.functional.circuit_breaker.state_transitions` (tags `...state.from`/`...state.to`), `darkpeak.functional.bulkhead.rejections` and `darkpeak.functional.timeout.expirations`, and the histogram `darkpeak.functional.pipeline.step.duration` (unit `s`, tags step name, pipeline name, `error.type`), plus the cache counters `darkpeak.functional.cache.requests` (tags `...cache.result`, `...cache.layer`, `...cache.name`) and `darkpeak.functional.cache.evictions` (tags `...cache.eviction.reason`, `...cache.name`), emitted by the internal `CacheTelemetry` from `MemoizeCache` and the dictionary fast paths (which look up with `TryGetValue` first so a hit costs no extra lookup), and the Mediator histogram `darkpeak.functional.mediator.request.duration` (unit `s`, tags `...mediator.message.type`, `error.type`) from `ResultTelemetryBehavior`. Keep tags low cardinality, name instruments in lower-case dotted OpenTelemetry style and use UCUM-style units such as `{attempt}`.
- **Zero cost when unobserved** — Instruments are guarded by `Instrument.Enabled` and tag values are computed lazily, so nothing is computed or allocated while no listener is subscribed.
- **`ActivityExtensions`** (`DarkPeak.Functional.Extensions`) — `RecordError(Activity?, Error)` and `RecordFailure` on `Result` and `Task<Result>`: set the activity status to `Error` and the `error.type` tag to the `Error` subtype name. The error message and thrown exceptions are deliberately not recorded.
- Tests use `MeterListener` and `ActivityListener` in a `[NotInParallel]` class (`TelemetryShould`); the telemetry sources are process-wide. Only `DarkPeak.Functional.OpenTelemetry` and its tests reference OpenTelemetry packages; core, Logging and Mediator must stay free of them.

### OpenTelemetry Setup Helpers (DarkPeak.Functional.OpenTelemetry)

- **`OpenTelemetryBuilderExtensions`** — `IOpenTelemetryBuilder.WithDarkPeakFunctional()` (subscribes both providers through `builder.Services.ConfigureOpenTelemetryMeterProvider`/`ConfigureOpenTelemetryTracerProvider`, so it works before or after `WithMetrics`/`WithTracing`), `MeterProviderBuilder.AddDarkPeakFunctional()` (`AddMeter`) and `TracerProviderBuilder.AddDarkPeakFunctional()` (`AddSource`), all using the `FunctionalTelemetry` name constants. The package adds no instrumentation, so new meters or sources must keep the single `DarkPeak.Functional` name or these helpers will not cover them.
- Depends on `DarkPeak.Functional` and `OpenTelemetry.Api.ProviderBuilderExtensions` only (Api, no SDK). The floor is 1.15.3, the first release without GHSA-g94r-2vxg-569j in `OpenTelemetry.Api`; `IOpenTelemetryBuilder` needs 1.8.0 at the very least. Do not raise it without a reason.
- Tests use the real SDK with `OpenTelemetry.Exporter.InMemory` and `OpenTelemetry.Extensions.Hosting`. The suite takes the SDK version from the `OpenTelemetryVersion` property (default `1.*`, the latest 1.x, which is the only version CI runs), for example `dotnet test --project tests/DarkPeak.Functional.OpenTelemetry.Tests -p:OpenTelemetryVersion=1.9.0`. Older SDKs (1.8.0, 1.9.0, 1.12.0, 1.15.3) were checked by hand; rerun them when the package's dependency changes.

### Messaging (DarkPeak.Functional.Messaging.*)

A message handler returns `Result<Unit, Error>`; the runtime turns the result into acknowledge, redeliver or dead-letter (`Disposition`: `Acknowledge`, `Redeliver(delay)`, `DeadLetter(reason, error)`). Handlers never touch a broker.

- **Abstractions** holds what application code and transports compile against: `IMessageHandler<T>`, `IBatchMessageHandler<T>`, `IRequestHandler<TRequest, TResponse>`, `IMessagePublisher`, `IMessageRequester`, `MessageContext`, `[MessageType]`, the `MessagingError` hierarchy (`DeserializationError`, `PublishError`, `UnknownMessageTypeError`, `MessagingConfigurationError`, `TransientError`, `PermanentError`), `MessagingErrors` (`IsPermanent`, `RetryAfterOf`, `IsRetryableInProcess`, `Cause`, `ForTheWire`), the transport SPI (`IMessageTransport`, `IRequestReplyTransport`, `IDeadLetterTransport`, `Delivery`, `OutboundMessage`, `ConsumeEndpoint`) and the outbox-store SPI (`IOutboxStore`, `OutboxClaim`, `OutboxEntry`). The runtime registers `AddDarkPeakMessaging`, the in-memory transport and store, the JSON serializer and the telemetry.
- **Wire names are stable strings.** `[MessageType("order.placed")]` names a type; never derive a wire name from a CLR type name. Messaging errors serialize through `AddMessagingErrorTypes()` with fixed discriminators (`messaging`, `deserialization`, `publish`, `unknownMessageType`, `messagingConfiguration`, `transient`, `permanent`); a new messaging error type must be added there. Errors leave the service through `ForTheWire()`, which drops an `InternalError`'s message and stack trace, also when it is the `Cause` of a transient or permanent error.
- **Failure model.** `PermanentError`, `DeserializationError`, `ValidationError` and `BadRequestError` dead-letter at once. Every other error is transient and counts toward `MaxDeliveryAttempts` (default 5, reason `MaxDeliveryAttemptsExceeded`), including `UnknownMessageTypeError`, `UnauthorizedError` and `ForbiddenError`. An outage (`IsOutage`, by default `CircuitBreakerOpenError` only) is **held**: the consumer that owns the delivery waits for the delay and for the gate, then handles the same delivery again, uncounted, so an outage adds nothing to `DeliveryAttempt` and never dead-letters on its own (a process-local counter cannot survive reassignment between competing consumers, so there is none and no `Redeliver` carries an "uncounted" flag; the broker's lock or consumer timeout bounds the hold, a stop hands the delivery back; the wait is the delay or backoff but never under 10 ms, so a circuit with no delay cannot spin a thread); with `PauseWhenCircuitOpen` the consumer also pauses. On an ordered endpoint an in-place retry does count (`DeliveryAttempt` rises without a broker redelivery); only an outage is uncounted. `RateLimitError` honours its `RetryAfter` and is counted; do not classify it as an outage. `Dispositions.Decide` is a pure function and is tested without a broker.
- **Settlement invariant.** Every flow that copies a message and then settles the original (retry, dead-letter, replay, outbox dispatch) confirms the copy first, and leaves the original unsettled when the copy fails. A transport must never settle before the copy is confirmed. On an ordered endpoint the runtime retries in place instead of republishing, so nothing overtakes a failing message.
- **Outbox leases.** Settling an outbox claim (`CompleteAsync`, `RescheduleAsync`, `ParkAsync`) takes the claim's `Guid` lease token; a stale, expired or reused token returns `ConflictError` with the code `OUTBOX_LEASE_LOST` and changes nothing. The dispatcher logs (217) and counts a dispatch only after the store confirmed the completion; a refused completion is only a store failure (225), because the next owner sends the entry again.
- **Capabilities are explicit.** `PublishOptions.DeliverAfter` is unsupported on some brokers; a transport that cannot delay a message returns a `PublishError` with the code `DELIVER_AFTER_UNSUPPORTED` and sends nothing. `ITransportHarness.SupportsDeliverAfter` (default true) says which contract applies. Delayed *redelivery* of failures must work on every broker.
- **Resilience policies.** `ConsumerOptions.Resilience` is a `ResiliencePolicy<Error>`; a narrower error type does not fit because a handler fails with any `Error`. Do not reimplement retry or circuit breaker: the runtime wraps each handler call in the policy and pauses the consumer when its circuit is open.
- **Observability.** Messaging has its own `MessagingTelemetry` `ActivitySource` and `Meter` with the shared `DarkPeak.Functional` names, like Mediator (core's `TelemetryHub` is internal): spans `publish {destination}` and `process {queue}` with W3C trace context in the message headers, histograms `darkpeak.functional.messaging.publish.duration`, `process.duration`, `request.duration` and `batch.size`, and counters `dead_letters`, `consumer.pauses`, `outbox.dispatch` and `operations`. Metric tags stay low cardinality: message ids and types and error messages are never metric tags. Logging uses `[LoggerMessage]` under the category `DarkPeak.Functional.Messaging`. Event IDs: 201 to 229 runtime, 301 to 399 RabbitMQ, 401 to 499 Service Bus, 501 and 502 Dapper store, 551 and 552 EF store, 601 to 699 Kafka, 701 to 799 SQS, 801 to 849 AspNet. The `darkpeak-` header prefix is reserved; bodies and headers are never logged.
- **Hosting.** Consumers, the outbox dispatcher and the replayer's callers run as hosted services on the application's `IServiceProvider`; each delivery gets a new scope. `IConsumerControl` pauses, resumes and reports consumers by name; the health check and the AspNet operations endpoints sit on it. A control call returns a `Result` and surfaces a transport failure (RabbitMQ's broker failure included, `CONSUMER_CONTROL_FAILED`); a call during shutdown fails with `CONSUMER_STOPPED`. The delivery gate opens only when no pause is wanted and the handle is known to be running, so a delivery never runs during a failed, cancelled or unfinished resume; a stopping consumer detaches its gate (no timer or wish touches the handle) before the handle is stopped. The in-memory transport tracks in-flight deliveries per ordering key on the queue together with the consumer that holds the key (it belongs to whoever holds its first delivery, and only that consumer may fill its window with more of it), so ordering holds across competing ordered consumers and a second one can never split a key. The operations endpoints are protected by an authorization policy that has no default, and the host refuses to start if the policy is undefined, the endpoints were never mapped, or any is anonymous. Dead-letter listings never include bodies or headers.
- **Tests.** The contract suites in `tests/Messaging.Contracts` (`TransportContract`, `OutboxStoreContract` and the harness interfaces `ITransportHarness` and `IOutboxStoreHarness`) are linked as source into each provider's test project; a provider implements the harness (including `NewOrderedQueue()`, because SQS needs FIFO queues and Service Bus needs sessions) and inherits the suite with `[InheritsTests]`. The in-memory transport passes the same suite, so the runtime tests and the skill examples (`MessagingExamplesShould`) run without Docker. Resolve consumers through a real `ServiceProvider` with `ValidateOnBuild` and `ValidateScopes`. The broker suites (RabbitMQ, Kafka and SQS (ElasticMQ, `softwaremill/elasticmq-native:1.7.1`) through Testcontainers, PostgreSQL for the Dapper and EF stores) run only where Docker is available, which is CI on ubuntu-latest, where the `build` job's TRX step fails the run if any of those classes did not run, skipped a case or passed too few. The SQS fixture creates only its own queues (a unique reply-queue prefix, no sweep, cleanup that ignores only a missing queue) and refuses a `DARKPEAK_SQS_ENDPOINT` on `amazonaws.com`. Azure Service Bus runs its contract against the Service Bus emulator in the separate `servicebus-emulator` CI job (emulator and SQL Server containers, the entities in `tests/DarkPeak.Functional.Messaging.AzureServiceBus.Tests/emulator/Config.json`); that suite drains its queues, so `EmulatorGuard` fails (not skips) the run for any connection string that is not a local `UseDevelopmentEmulator=true` one, the job reads its TRX with the shared `.github/scripts/Assert-TestResults.ps1` (at least 18 cases passed, none skipped or failed, named cases present) instead of parsing console text, because `dotnet test` reports an all-skipped run as passed, and `DARKPEAK_SERVICEBUS_CONNECTION_STRING` is set in that job only. The Service Bus and SQS adapters also run the whole contract against an in-process fake broker on every build. The offline tests of an adapter prove mapping and failure handling, not a live broker. Say which is which when you report results.
- **Adding a transport**: implement `IMessageTransport` and, if the broker can, `IRequestReplyTransport` and `IDeadLetterTransport`; add `Use<Broker>()` on `IMessagingBuilder`; implement the harness; start event IDs in the package's reserved range; add the package to `Skill.Tests`, the SKILL.md table, `references/messaging-providers.md`, `docs/articles/messaging-providers.md`, `docs/docfx.json` and the README table.

### Extensions Namespace (`DarkPeak.Functional.Extensions`)

- **`TypeConversionExtensions`** — Cross-type conversions (Option↔Result↔Either)
- **`TaskOptionExtensions`** / **`TaskResultExtensions`** / **`TaskValidationExtensions`** — Fluent async chaining on `Task<Option<T>>`, `Task<Result<T, TError>>`, and `Task<Validation<T, TError>>`. Includes concurrent `Join` (arities 2-8), `ZipWithAsync` (Validation, arities 2-8), `SequenceAsync`, `TraverseAsync`, `SequenceParallel`, and `TraverseParallel`. `Join` on `Task<Result>` and on `Task<Option>` fails fast in time through the internal `FailFast.FirstFailureAsync` (static-imported): it watches the original tasks (no wrapper tasks, so nothing of its own goes unobserved) and returns the first `Failure`/`None` or rethrows the first exception or cancellation as soon as it completes. It checks the task `Task.WhenAny` reports first, and already-finished tasks in argument order; a success tuple keeps argument order. It has no token, so the other tasks keep running; on an early return or throw it attaches an `OnlyOnFaulted` continuation to every unchecked task (`ObserveFault`), so their later faults never raise `UnobservedTaskException`, without awaiting them. The `Validation` overloads still await `Task.WhenAll` to accumulate every error.
- **`EitherExtensions`** — GetLeftOrDefault, GetRightOrDefault, Flatten, Merge, Partition
- **`ValidationExtensions`** — Apply (error accumulation), ZipWith (applicative combinator), Sequence, Traverse, Join (error-accumulating), ToResult/ToValidation interop
- **`OptionExtensions`** / **`ResultExtensions`** — Collection operations (Choose, Partition, Sequence, Traverse, Join), async variants (SequenceAsync, TraverseAsync, PartitionAsync, ChooseAsync), parallel variants (SequenceParallel, TraverseParallel, PartitionParallel, ChooseParallel). `SequenceParallel` and `TraverseParallel` fail fast through `FailFast.SequenceAsync`: they enumerate the input once (so every selector call starts first), check already-complete tasks in input order, then the rest with `Task.WhenEach`, return the first `Failure`/`None` or rethrow the first exception, keep input order on success and observe the faults of the tasks they did not wait for. `PartitionParallel` and `ChooseParallel` need every result and await `Task.WhenAll`.
- **`Pipeline`** — Pipe/Compose extensions for ad-hoc function composition, fluent `Pipeline.Create<TInput, TError>()` builder for reusable workflows with sync/async steps. `Pipeline.Create<TInput, TError>(name)` names the pipeline, `Then`/`ThenAsync(stepName, ...)` name steps (default `step_N`), and `Observe(IPipelineObserver)` adds an additive observer for the whole pipeline. These are default interface members so third-party builder implementations keep compiling; the builders in `Pipeline.cs` resolve names and observers at `Build()`, so call order does not matter.
- **`AsyncEnumerableExtensions`** — Stream operations on plain `IAsyncEnumerable<T>` that the BCL does not provide: `MapAsync`/`FilterAsync`/`BindAsync` (Task delegates), `Tap`/`TapAsync`, `Scan`/`ScanAsync`, `Unfold`/`UnfoldAsync`, `Buffer` and `ForEachAsync`. For synchronous delegates use the BCL `Select`/`Where`/`SelectMany`. Monad-specific stream operations (for example `Choose` and `FirstOrNoneAsync`) live in `AsyncEnumerableOptionExtensions`, `AsyncEnumerableResultExtensions`, `AsyncEnumerableValidationExtensions` and `AsyncEnumerableTypeConversionExtensions`.

### Type Hierarchy Pattern

Each monadic type follows this structure:
1. C# 15 `closed record` base defining the interface (e.g., `Option<T>`). A closed record is implicitly abstract, and only types in this assembly can derive from it, so consumers get exhaustive switch expressions without a discard arm.
2. Concrete sealed records for each case (e.g., `Some<T>`, `None<T>`)
3. Static factory class for convenient construction (e.g., `Option.Some()`, `Option.None<T>()`)
4. Extension methods in the `Extensions` namespace for additional operations

Do not add new general-purpose union types; consumers declare C# 15 `union` types in their own code. Inside the library, prefer switching over the case records (with an explicit `null` arm in switch statements) to check-then-`Match` code with throwing dummy branches.

## Key Conventions

### Exhaustive Pattern Matching
Use `Match()` or a switch expression to handle all cases explicitly rather than checking `IsSome`/`IsSuccess`/`IsLeft` and casting:
```csharp
var result = option.Match(
    some: value => $"Got {value}",
    none: () => "Nothing"
);

var text = option switch
{
    Some<int>(var value) => $"Got {value}",
    None<int> => "Nothing",
};
```

### LINQ Support
All monadic types support LINQ query syntax via `Select`, `SelectMany`, and `Where`:
```csharp
var result = from x in option
             from y in Option.Some(x * 2)
             where y > 5
             select y;
```

### Error Type Constraint
`Result<T, TError>` requires `TError : Error`. Create domain-specific errors by inheriting from `Error` or using provided types like `ValidationError`, `NotFoundError`.

### Async Variants
All operations have async counterparts suffixed with `Async` (e.g., `Map` → `MapAsync`, `Bind` → `BindAsync`).

### Testing Framework
Tests use TUnit (`[Test]` attribute) with async assertions (`await Assert.That(...)`). The solution uses Microsoft.Testing.Platform via `global.json` opt-in, so tests are run with `dotnet test --solution DarkPeak.Functional.slnx`. Code coverage is collected via the built-in `Microsoft.Testing.Extensions.CodeCoverage` (transitive from TUnit) using the `--coverage` flag.

### Commit Messages
This project uses [Conventional Commits](https://www.conventionalcommits.org/) (e.g., `feat:`, `fix:`, `docs:`, `test:`, `chore:`). Versions are derived automatically by GitVersion.

## CI/CD

- **GitVersion** (TrunkBased mode) derives SemVer from conventional commit subjects, ignoring commit lists in squash merge bodies.
- **CI workflow** (`ci.yml`) builds, tests, packs, and uploads artifacts on every push to `main` and every PR — but does NOT publish or release. Besides the main `build` job (ubuntu, every test project) it has `storage-platforms`, which runs `DarkPeak.Functional.Storage.Tests` on ubuntu, macos and windows (the local store publishes differently on each, so the cross-process race and killed-writer cases must pass on all three, and the job fails if they did not run), and `storage-emulators`, which starts the pinned images `mcr.microsoft.com/azure-storage/azurite:3.38.0` and `versity/versitygw:v1.12.0` (an S3-compatible gateway with its POSIX backend in sidecar mode, `posix --sidecar <metadata-dir> <data-dir>`, on `:7070`) with Docker and runs the Azure and S3 emulator suites, then the S3 tests with the oldest supported SDK (`-p:AwsSdkS3Version=4.0.18.3`). Each of those jobs reads its TRX with `.github/scripts/Assert-TestResults.ps1`, which fails when the class did not run, when a case was skipped for a reason other than the contract's deliberate skips, when too few passed, or (on the platform matrix) when either cross-process case did not pass. A fourth job, `servicebus-emulator`, runs the Azure Service Bus transport contract against a throwaway emulator and its SQL Server container (see "Messaging", Tests); it reads its TRX with the same script (`-Class ServiceBusTransportShould -MinimumPassed 18 -NoSkips`, plus required case names), so a skipped fixture or a short run fails, and the `build` job skips those cases. The `build` job itself reads the TRX of its Docker-backed classes in a step after `Test` (`RabbitMqTransportShould` 18, `KafkaTransportShould` 21, `SqsTransportShould` 18, `DapperOutboxStoreShould` 21, `EntityFrameworkOutboxStoreShould` 23, each `-NoSkips`, with named cases, one script call per class because the script adds the minimum over classes and a later success must not hide an earlier failure), so a suite that never started (no Docker, a missing image) fails the build instead of passing silently
- **Storage parity workflow** (`storage-parity.yml`) is manual (`workflow_dispatch`), never part of CI or release. It runs the shared contract suite against a real Azure Blob container and/or a real S3 bucket through the `storage-parity` environment with GitHub OIDC for both clouds and no stored credentials: `azure/login` with the variables `STORAGE_PARITY_AZURE_CLIENT_ID`, `..._TENANT_ID`, `..._SUBSCRIPTION_ID` and a plain `STORAGE_PARITY_AZURE_CONTAINER_URL` (no SAS; `DefaultAzureCredential` picks up the login), and `aws-actions/configure-aws-credentials` with `STORAGE_PARITY_AWS_ROLE_ARN`, `STORAGE_PARITY_AWS_REGION` and `STORAGE_PARITY_S3_BUCKET`. An optional second role, `STORAGE_PARITY_AWS_NOLIST_ROLE_ARN`, without `s3:ListBucket` enables the two checks for such a principal (its temporary credentials travel as masked step outputs). It validates its variables and fails loudly when a selected provider's settings are missing, reads the TRX to prove the fixtures ran, and documents in its header what is and is not run and the cleanup it relies on (a lifecycle rule on `parity/` and, on S3, `AbortIncompleteMultipartUpload`)
- **Release workflow** (`release.yml`) is triggered manually via `workflow_dispatch`. Leave `version` blank for GitVersion or supply a SemVer base (`major.minor.patch`, without `v`). The `prerelease` switch appends `-prerelease-<short SHA>` and marks the GitHub Release as a prerelease. The workflow rejects an existing `v<version>` tag before building. It builds, tests, packs all libraries (iterates `src/*/`) with the same version, publishes to NuGet, creates a git tag, and creates a GitHub Release.
- **Docs workflow** (`docs.yml`) builds and deploys DocFX API documentation to GitHub Pages
- **PR Labeler workflow** (`pr-labeler.yml`) auto-labels PRs based on conventional commit title prefixes (e.g., `feat:` → `enhancement`, `fix:` → `bug`, `docs:` → `documentation`, `!` suffix → `breaking`)
- **Dependabot** monitors GitHub Actions weekly and NuGet production dependencies (ignoring minor/patch updates for ASP.NET, System.Net.Http, `System.Threading.RateLimiting`, `OpenTelemetry.Api.ProviderBuilderExtensions`, `AWSSDK.S3` and the messaging SDKs `RabbitMQ.Client`, `Azure.Messaging.ServiceBus`, `Confluent.Kafka` and `AWSSDK.SQS` to preserve package floors)
- **NuGet** uses [trusted publishing](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing) from `release.yml` in the `production` environment. After packing, `NuGet/login@v1` exchanges the job's GitHub OIDC token for a one-hour nuget.org API key immediately before the push. No stored API key is required.
- **Directory.Build.props** at the repo root provides shared build configuration (target framework, nullable, NuGet metadata) for all projects

## Maintaining the agent skill

This repository also ships an agent skill, `darkpeak-functional`, that makes coding agents write strictly functional C# (immutable records, unions, LINQ) on top of these libraries. It triggers on all C# being written, so consumers install it on purpose, and this repository enables it for itself (see "Rules for the skill"). It must stay accurate as the libraries grow. Keep it in step with the code, in the same PR as the API change.

### Layout

```
.github/plugin/marketplace.json        # Copilot CLI, Copilot app and VS Code catalog
.claude-plugin/marketplace.json        # Claude Code catalog (same plugin entry)
.github/copilot/settings.json          # Enables the plugin for sessions in this repository
plugins/darkpeak-functional/
├── plugin.json                        # Agent Plugins manifest (Copilot, VS Code)
├── .claude-plugin/plugin.json         # Claude Code manifest
└── skills/darkpeak-functional/
    ├── SKILL.md                       # Compact router; loaded on every C# task (max 250 lines)
    ├── references/*.md                # One file per package or topic, loaded on demand
    └── examples/*.cs                  # Compiled code that the references quote
tests/DarkPeak.Functional.Skill.Tests/ # Drift tests: examples, manifests and API coverage
```

The marketplace, plugin and skill are all named `darkpeak-functional` (install id `darkpeak-functional@darkpeak-functional`).

### When the skill must change

Update the skill whenever a change adds, renames, removes or deprecates a public type or extension method, adds or removes a package, or changes behaviour that the references describe (defaults, error mapping, ordering, thread safety). Describe what the code does now, and fix a reference that turns out to be wrong. Do not document behaviour you have not run.

### Checklist: adding a package

1. Add a `ProjectReference` to the new `src/*` project in `tests/DarkPeak.Functional.Skill.Tests/DarkPeak.Functional.Skill.Tests.csproj`.
2. Write `references/<topic>.md`: what it is for, a table of needs and APIs, verbatim code excerpts, "Do not hand-roll", "Gotchas", and a final `API index:` line listing every public type and static or extension method name.
3. Add the code to `examples/<Topic>.cs` (namespace `Examples.<Topic>`). Every ```` ```csharp ```` block in the skill must be a verbatim excerpt of an example; use ```` ```text ```` for anything that is not compiled.
4. Add one row to the "Already exists, do not hand-roll" table in `SKILL.md` that names the package id and links the reference. A row may name several closely related packages and share a reference (the `Messaging.*` packages share `messaging`, `messaging-providers`, `messaging-outbox` and `messaging-operations`), as long as every package id appears in a row. Behavior that needs a running host, such as DI registration, is covered by `MessagingExamplesShould`, which runs the skill examples through a real container; add a case there when a new example registers services.
5. Bump the skill version (below) and run the drift tests.

### Drift tests

```bash
dotnet test --solution DarkPeak.Functional.slnx --filter "DarkPeak.Functional.Skill.Tests"
```

They fail the build when:

- an example no longer compiles against the real packages (the examples are linked into the test project);
- a ```` ```csharp ```` block in `SKILL.md` or `references/` is not a verbatim excerpt of an example;
- a public type, or a public static or extension method, of any package is not mentioned in `SKILL.md` or `references/*.md` and is not in `api-coverage-allowlist.txt` (a stale entry also fails);
- a project under `src/` is not referenced by the test project, or has no `SKILL.md` table row linking a reference;
- the two catalogs and the two plugin manifests disagree on name or version, a link is broken, or `SKILL.md` exceeds its line limit or breaks the description rules;
- `.github/copilot/settings.json` does not parse, or its marketplace name, repository or plugin id no longer match the catalogs and manifests, or a copy of the skill sits under `.github/skills`, `.claude/skills` or `.agents/skills`.

The coverage check matches names only: it cannot see overloads, instance methods or changed behaviour, so review the references by hand when behaviour changes. A name that is deliberately undocumented goes in `tests/DarkPeak.Functional.Skill.Tests/api-coverage-allowlist.txt` with a reason.

### Versioning

The plugin has its own SemVer, independent of the NuGet version. Set the same version in `plugins/darkpeak-functional/plugin.json`, `plugins/darkpeak-functional/.claude-plugin/plugin.json` and both marketplace catalogs. The tests only check that they agree, so remember to bump it with every skill change:

- **patch** for content fixes and clarifications;
- **minor** for coverage of a new package or feature;
- **major** for changes to the style rules, because they change the code agents write.

Skill-only changes use `docs:` or `chore:` commits, because no NuGet package changes. A PR that also changes public API keeps its own commit type.

### Rules for the skill

- It is opt-in for consumers and enabled for this repository. `.github/copilot/settings.json` registers this repository's own marketplace (`extraKnownMarketplaces`) and turns the plugin on (`enabledPlugins`: `darkpeak-functional@darkpeak-functional`), so Copilot sessions here load the skill once the folder is trusted. Consumers still install it on purpose. Never place the skill under `.github/skills`, `.claude/skills` or `.agents/skills`: it would load a second copy next to the plugin and drift from it.
- Consequences of enabling it here:
  - Repository instructions override the skill, and the skill says so itself. When this file and the skill disagree, this file wins. The style rules apply to code that consumers write; the library's own internals may stay imperative where performance needs it (locks, mutable state in policies and caches, hot paths).
  - Inside this repository every package is referenced with a `ProjectReference`. Never run `dotnet add package DarkPeak.Functional` (or any `DarkPeak.Functional.*` package) here, even though the skill's preflight suggests it for projects that lack the core package.
  - The entry resolves the published plugin from `main` (`source: github`, `andy-c-jones/DarkPeak.Functional`), not from the working tree. An edit to the skill reaches agents, in this repository too, only after it is merged, so the drift tests are the check before merge. With the Copilot CLI (1.0.130), the first session in a trusted folder installs the plugin and the skill loads from the next session.
- Keep the marketplace name, repository and plugin id in `.github/copilot/settings.json` in step with the catalogs and manifests. The drift tests check them.
- Keep `SKILL.md` short, because it loads on every C# task. Put detail in `references/`, and keep the description's trigger conditions explicit (writing, editing, refactoring, testing and reviewing C#, not read-only explanation).
- When you change the description or style rules, run through `tests/DarkPeak.Functional.Skill.Tests/trigger-prompts.md` by hand.
