# DarkPeak.Functional

A functional programming library for .NET 11 providing monadic types and railway-oriented programming patterns.

> **Upgrading from 1.x?** Version 2.0 requires .NET 11, closes the `Option`, `Result`, `Validation` and `Either` hierarchies, and replaces `OneOf` with C# 15 unions. See [Migrating to 2.0](articles/migrating-to-2.0.md).

## Core Types

- **[Option&lt;T&gt;](articles/option.md)** — Eliminates null reference exceptions with explicit presence/absence
- **[Result&lt;T, TError&gt;](articles/result.md)** — Railway-oriented error handling without exceptions
- **[Either&lt;TLeft, TRight&gt;](articles/either.md)** — Symmetric dual-value type for branching logic
- **[Validation&lt;T, TError&gt;](articles/validation.md)** — Accumulates multiple errors instead of short-circuiting

Each type is a C# 15 `closed record`, so a switch expression over its cases is exhaustive without a discard arm.

## Resilience & Caching

- **[Retry](articles/retry.md)** — Configurable retry policies with backoff strategies
- **[Rate limiting](articles/rate-limiting.md)** — Limit admissions over time with fixed windows, sliding windows or token buckets
- **[Circuit Breaker](articles/circuit-breaker.md)** — Prevents cascading failures by short-circuiting requests to failing dependencies
- **[Memoize](articles/memoize.md)** — Function caching with TTL, LRU eviction, and distributed cache support

## Integration Packages

- **[DarkPeak.Functional.Http](articles/http.md)** — Wraps `HttpClient` in `Result<T, Error>` for exception-free HTTP communication
- **[DarkPeak.Functional.AspNet](articles/aspnet.md)** — Converts `Result<T, Error>` to `IResult` and `ProblemDetails` for minimal APIs
- **[DarkPeak.Functional.Redis](articles/redis.md)** — Redis distributed cache provider for `Memoize` and `MemoizeResult`
- **[DarkPeak.Functional.Dapper](articles/dapper.md)** — Wraps Dapper queries and commands in `Result<T, Error>` with typed database error mapping
- **[DarkPeak.Functional.EntityFramework](articles/entity-framework.md)** — Wraps EF Core operations in `Result<T, Error>` with typed error handling
- **[DarkPeak.Functional.HealthChecks](articles/health-checks.md)** — Exposes circuit breaker and cache provider status via ASP.NET Core `IHealthCheck` implementations
- **[DarkPeak.Functional.Logging](articles/logging.md)** — `ILogger` integration: log failed `Result`s, empty `Option`s and invalid `Validation`s, plus retry attempts, circuit breaker transitions, rate limit and bulkhead rejections, pipeline steps and cache hits, misses and evictions
- **[OpenTelemetry](articles/telemetry.md)** — Metrics and traces for the resilience policies, pipelines and caches, and `RecordFailure` for failed results, built into the core package with no OpenTelemetry package reference. The optional `DarkPeak.Functional.OpenTelemetry` package subscribes the OpenTelemetry builders with one call (`WithDarkPeakFunctional()`)
- **[DarkPeak.Functional.Mediator](articles/mediator.md)** — Integrates `Result<T, Error>` with [Mediator](https://github.com/martinothamar/Mediator) for source-generated CQRS pipelines, with validation, exception handling and telemetry behaviors
- **[DarkPeak.Functional.Storage](articles/storage.md)** — One small key-based `IObjectStore` with streaming reads and writes, atomic create-only and typed errors, implemented natively for a local directory, Azure Blob Storage (`.AzureBlobs`) and Amazon S3 (`.S3`)

## Quick Start

```csharp
using DarkPeak.Functional;

// Option — no more nulls
Option<string> name = Option.Some("Alice");
var greeting = name.Map(n => $"Hello, {n}!");

// Result — railway-oriented programming
Result<int, ValidationError> parsed = Result.Success<int, ValidationError>(42);
var doubled = parsed.Map(x => x * 2);

// Exhaustive switch — the closed hierarchy needs no discard arm
var description = doubled switch
{
    Success<int, ValidationError>(var value) => $"Doubled: {value}",
    Failure<int, ValidationError>(var error) => $"Error: {error.Message}",
};

// Fluent chaining
var result = await Option.Some("42")
    .ToResult(new ValidationError { Message = "Missing" })
    .Map(int.Parse)
    .Map(x => x * 2)
    .Match(
        success: x => $"Result: {x}",
        failure: e => $"Error: {e.Message}");
```

## Installation

```
dotnet add package DarkPeak.Functional
```

## Learn More

- [Getting Started](articles/getting-started.md) — Installation, concepts, and first steps
- [Migrating to 2.0](articles/migrating-to-2.0.md) — .NET 11, closed hierarchies, and replacing `OneOf` with C# unions
- [Orchestration](articles/orchestration.md) — Combining Validation and Result pipelines in real-world scenarios
- [Example: Blazor Form](articles/example-blazor-form.md) — Using Validation in a Blazor component with inline field errors
- [API Reference](api/index.md) — Full API documentation generated from source
