---
name: darkpeak-functional
description: Write, edit, refactor, review or test C# (.cs, .csx, .razor, file-based apps) in a strictly functional, immutable style on .NET 11 / C# 15 using the DarkPeak.Functional libraries. Use whenever C# is being written or changed, even if the user never mentions functional programming, DarkPeak, Option, Result or LINQ. Covers new types, services, handlers, controllers, minimal APIs, DTOs, validation, error handling, null handling, retries, timeouts, caching, HTTP calls, database access (Dapper, EF Core), CQRS/Mediator, health checks, message queues, LINQ, async code and tests. Enforces records with init/required members, with-expressions, immutable collections, closed hierarchies and C# 15 unions, LINQ and pattern matching over loops and mutation, Option over null, Result and Validation over exceptions for expected failures, and library features (Sequence, Traverse, Join, Retry, CircuitBreaker, Memoize, ToIResult) over hand-rolled helpers. Not for read-only explanation of existing code or non-C# work.
---

# DarkPeak.Functional: functional C#

Applies to every C# change you make. The code you write or modify is immutable, expression-based and built on the DarkPeak.Functional types for absence, failure, validation, resilience, caching and integrations. Leave untouched code alone unless asked. Repository instructions and the user's explicit requests override this skill: follow them and say which rule you skipped.

- **Before coding:** run the preflight. Check "Already exists" before writing any helper, even a small one (retry loop, null check, error list, cache, `Task.WhenAll` plumbing, `ProblemDetails` mapping).
- **Inner loop:** write in the style below, build, fix. Treat CS8509 (non-exhaustive switch) and nullable warnings as errors. Run the narrowest tests.
- **Finish gate:** the checklist at the end.

## Preflight

| Check (once per task) | If |
|---|---|
| `TargetFramework` (csproj, `Directory.Build.props`), `global.json`, `dotnet --version` | `net11.0` or later with the .NET 11 SDK: full style, including `closed record` and `union`, and the packages. |
| | `net10.0` or lower, or an SDK without C# 15: style rules only (records, `init`, `with`, LINQ, patterns, immutable collections, sealed-record hierarchies). No `closed`, no `union`, and do not add 2.x packages. If a 1.x package is already referenced, this skill describes 2.x: read the installed version's real API before using anything from it. |
| Which `DarkPeak.Functional*` packages the project references (`*.csproj`, `Directory.Packages.props`) | Core missing on `net11.0`: run `dotnet add package DarkPeak.Functional` at the first need for `Option`/`Result`/`Validation` and say so in your summary. Add an integration package only when it replaces hand-written code for a technology the project already uses. |
| Repository instructions (`AGENTS.md`, `copilot-instructions.md`, `CONTRIBUTING`) and the user's request | Forbidden new dependencies: add no package, apply the style only, and say so. |

## Write this

| Write | Not |
|---|---|
| `sealed record` with `required` + `init` members, or a positional record | Mutable class with setters |
| `order with { Status = Paid }` | `order.Status = Paid` |
| `ImmutableArray<T>`, `IReadOnlyList<T>`, `FrozenDictionary`, collection expressions | `List<T>`/`Dictionary` mutated or exposed in a signature |
| `closed record` base, sealed cases, switch with no `_` arm | `enum` + `switch`, flags, abstract class with virtual methods |
| `union Contact(Email, Phone)` with one record per case and a `null` arm | `object`, `OneOf`, string discriminators |
| `Option<T>` returns, `FirstOrNone`, `TryGetValueAsOption` | `return null`, `T?` as "missing", `FirstOrDefault` + null check |
| `Result<T, Error>` for expected failures; domain errors as `sealed record X : Error` | `throw` for not found, invalid input or conflict; `out` parameters; `(bool, string)` tuples |
| `Validation` + `ZipWith`/`ValidationPipeline`, then `ToResult()` | Validation that stops at the first error; `List<string> errors` loops |
| `Map`, `Bind`, `Tap`, query syntax (`from ... select`) | `if (!result.IsSuccess) return ...` ladders; `GetValueOrThrow()` after a check |
| `Match(...)` or a switch over the cases | `IsSome` + cast; `_ =>` on a closed type |
| LINQ: `Select`, `Where`, `Sum`, `Aggregate`, `GroupBy`, `CountBy` | `foreach` + mutable accumulator, index `for` loops |
| `Traverse`, `Sequence`, `Choose`, `Partition` over `Option`/`Result`/`Validation` | Loop that fills a value list and an error list |
| `Join`, `TraverseParallel` for independent async calls | `Task.WhenAll` + unpacking by hand |
| Expression-bodied members, switch expressions, `is` patterns | Statement blocks with temporary mutable locals |
| Pure `static` functions; effects passed in as `Func`/interfaces at the edge | I/O mixed into computation |

## Already exists, do not hand-roll (even small helpers)

| Need | Use | Package | Read |
|---|---|---|---|
| Missing value, expected failure, accumulated errors, two outcomes, `Unit` | `Option`, `Result`, `Validation`, `Either`, `Error` subtypes, `ToResult(() => ...)` for throwing code | `DarkPeak.Functional` | [core-types](references/core-types.md) |
| Many values, concurrent calls, pipelines, async streams | `Sequence`, `Traverse`, `Join`, `Pipeline`, `ValidationPipeline`, `IAsyncEnumerable` extensions | `DarkPeak.Functional` | [core-composition](references/core-composition.md) |
| Retry and backoff, rate limits, circuit breaker, bulkhead, timeout, composed policy | `Retry`, `RateLimit`, `CircuitBreaker`, `Bulkhead`, `TimeoutPolicy.Create()`, `ResiliencePolicy` | `DarkPeak.Functional` | [core-resilience](references/core-resilience.md) |
| Named singleton policies, startup-validated configuration, typed HTTP/Redis registration and explicit memoized delegates/decorators | `AddDarkPeakFunctional`, `AddFunctionalHttpClient`, `AddFunctionalRedisCache`, `AddDarkPeakFunctionalChecks`, `AddMemoizedFunction`, `AddMemoizedResultFunction`, `AddMemoizedDecorator` | `DarkPeak.Functional.DependencyInjection` and integration packages | [dependency-injection](references/dependency-injection.md) |
| Function result caching with TTL/LRU, cache only successes | `Memoize`, `MemoizeResult`, `ICacheProvider` | `DarkPeak.Functional` | [core-caching](references/core-caching.md) |
| Distributed cache for memoized functions | `RedisCacheProvider` | `DarkPeak.Functional.Redis` | [redis](references/redis.md) |
| JSON for `Option`, `Result`, `Either`, `Validation`, `Error` (no custom converters) | `AddErrorType`, `UnrecognizedError`, `CompactOptionJsonConverter`, `AddHttpErrorTypes` | `DarkPeak.Functional` | [json](references/json.md) |
| Outbound HTTP returning JSON, text, streams, bytes | `GetResultAsync`, `PostResultAsync`, `SendResultAsync`, ... | `DarkPeak.Functional.Http` | [http](references/http.md) |
| Minimal API responses and `ProblemDetails` from a `Result` | `ToIResult`, `ToCreatedResult`, `ToProblemDetails` | `DarkPeak.Functional.AspNet` | [aspnet](references/aspnet.md) |
| SQL with Dapper, transactions | `QueryResultAsync`, `ExecuteResultAsync`, `ExecuteInTransactionAsync` | `DarkPeak.Functional.Dapper` | [dapper](references/dapper.md) |
| EF Core queries, saves, transactions | `FirstOrDefaultResultAsync`, `SaveChangesResultAsync`, `ExecuteInTransactionAsync` | `DarkPeak.Functional.EntityFramework` | [entityframework](references/entityframework.md) |
| CQRS handlers returning `Result`, validation, exception and telemetry behaviours | `IResultCommand<T>`, `IResultQuery<T>`, `IValidate`, `SendResult`, `AddDarkPeakMediatorBehaviors`, `AddDarkPeakMediatorTelemetry` | `DarkPeak.Functional.Mediator` | [mediator](references/mediator.md) |
| Whole objects by key on a local directory, Azure Blob Storage or Amazon S3: streaming reads and writes, atomic create-only, listing | `IObjectStore`, `StorageKey`, `StoragePrefix`, `WriteMode`, `WriteAsync`, `ReadAsync`, `AddLocalObjectStore`, `AddAzureBlobObjectStore`, `AddS3ObjectStore` | `DarkPeak.Functional.Storage`, `DarkPeak.Functional.Storage.AzureBlobs`, `DarkPeak.Functional.Storage.S3` | [storage](references/storage.md) |
| Health checks for breakers and caches | `AddCircuitBreakerHealthCheck`, `AddCacheProviderHealthCheck` | `DarkPeak.Functional.HealthChecks` | [healthchecks](references/healthchecks.md) |
| Logging failed results, empty options, invalid validations, retries, breaker state, pipeline steps and cache activity (project already uses `ILogger`) | `LogOnFailure`, `LogOnNone`, `LogOnInvalid`, `WithLogging` | `DarkPeak.Functional.Logging` | [observability](references/observability.md) |
| Subscribing an OpenTelemetry host to the library's metrics and traces (project already uses OpenTelemetry) | `WithDarkPeakFunctional`, `AddDarkPeakFunctional`, `RecordFailure` | `DarkPeak.Functional.OpenTelemetry` | [observability](references/observability.md) |
| Message queues and events: publishing, consumers with per-message ack, retry and dead-letter, request/reply, batches, ordering, dead-letter replay, in-memory transport for tests | `AddDarkPeakMessaging`, `IMessagePublisher`, `IMessageHandler<T>`, `AddConsumer`, `AddRequester`, `AddDeadLetterReplay`, `UseInMemory` | `DarkPeak.Functional.Messaging`, `DarkPeak.Functional.Messaging.Abstractions` | [messaging](references/messaging.md) |
| Connecting messaging to RabbitMQ, Kafka, Azure Service Bus or Amazon SQS | `UseRabbitMQ`, `UseKafka`, `KafkaTransportOptions`, `UseAzureServiceBus`, `ServiceBusTransportOptions`, `UseAmazonSqs`, `SqsOptions` | `DarkPeak.Functional.Messaging.RabbitMQ`, `DarkPeak.Functional.Messaging.Kafka`, `DarkPeak.Functional.Messaging.AzureServiceBus`, `DarkPeak.Functional.Messaging.AmazonSqs` | [messaging-providers](references/messaging-providers.md) |
| Transactional outbox and idempotent inbox for messaging, on PostgreSQL or SQLite | `AddOutboxDispatcher`, `AddToOutboxAsync`, `TryRecordInboxAsync`, `UseDapperOutbox`, `UseEntityFrameworkOutbox` | `DarkPeak.Functional.Messaging.Dapper`, `DarkPeak.Functional.Messaging.EntityFramework` | [messaging-outbox](references/messaging-outbox.md) |
| Messaging health checks, and protected endpoints to pause consumers and replay dead letters | `AddMessagingHealthCheck`, `AddConsumerHealthCheck`, `AddMessagingOperations`, `MapMessagingOperations` | `DarkPeak.Functional.Messaging.HealthChecks`, `DarkPeak.Functional.Messaging.AspNet` | [messaging-operations](references/messaging-operations.md) |

Load only the reference that matches the task. A new package gets one more row here (see `.github/copilot-instructions.md`).

## Boundaries

- Frameworks that need mutable types (EF entities, `IOptions<T>` classes, serializer DTOs, model binding) stay at the edge. Map to an immutable domain record straight away with a pure `static` method, and never pass the mutable type into domain functions or return it from them. See [Boundaries.cs](examples/Boundaries.cs).
- Third-party code that throws: convert once at the edge with `ResultExtensions.ToResult(() => ...)` or `ToResultAsync`. Catch nowhere else, and never swallow exceptions.
- Hosted services, middleware and endpoints are thin imperative shells that call pure functions.
- A measured hot path may use local mutation behind an immutable API. Benchmark first.

## C# 15 status

`closed record` and `union` compile with the default language version of `net11.0` on .NET SDK 11.0.101, with no preview flag, and need the .NET 11 SDK. Give each union case its own record, switch exhaustively, and add a `null` arm that throws because `default(union)` holds no value. Details: [style](references/style.md).

## Finish gate

- [ ] New types have no public setters, and no mutable collection in any public signature.
- [ ] No `null` is returned or accepted to mean "missing": use `Option`.
- [ ] No exception is thrown for an expected failure; throwing third-party calls are converted at the edge.
- [ ] No hand-rolled retry, cache, limiter, `Task.WhenAll` plumbing or error-accumulating loop.
- [ ] Switches over closed types and unions have no `_` arm, and the build has no CS8509.
- [ ] Loops remain only where each iteration is an effect.
- [ ] Effects are isolated at the edges and the pure core has tests.
- [ ] Build and tests pass. The summary lists added package references and any rule you skipped, with the reason.

## Where to read next

| Need | File |
|---|---|
| Style rules with compiled code | [style](references/style.md), [examples/Style.cs](examples/Style.cs) |
| Core types and conversions | [core-types](references/core-types.md), [examples/CoreTypes.cs](examples/CoreTypes.cs) |
| Collections, concurrency, pipelines, streams | [core-composition](references/core-composition.md), [examples/Composition.cs](examples/Composition.cs) |
| Resilience and caching | [core-resilience](references/core-resilience.md), [core-caching](references/core-caching.md) |
| Logging and OpenTelemetry for the library's own signals | [observability](references/observability.md), [examples/Observability.cs](examples/Observability.cs) |
| An integration package | the reference in the table above |
