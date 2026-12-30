# DarkPeak.Functional

[![CI](https://github.com/andy-c-jones/DarkPeak.Functional/actions/workflows/ci.yml/badge.svg)](https://github.com/andy-c-jones/DarkPeak.Functional/actions/workflows/ci.yml)

A functional programming library for .NET 11 providing monadic types and railway-oriented programming patterns.

> **2.0 is a breaking release.** It requires .NET 11 (C# 15), makes `Option`, `Result`, `Validation` and `Either` closed hierarchies, and removes `OneOf` in favour of C# 15 unions. Projects on .NET 10 should stay on 1.x. See [Migrating to 2.0](docs/articles/migrating-to-2.0.md).

## Packages

| Package | Version | Description |
|---------|---------|-------------|
| **DarkPeak.Functional** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.svg)](https://www.nuget.org/packages/DarkPeak.Functional/) | Core library providing monadic types (`Option`, `Result`, `Either`, `Validation`) as C# 15 closed records, `IAsyncEnumerable` functional extensions, retry policies with backoff strategies, circuit breaker, memoization with TTL/LRU support, and `MemoizeResult` for caching only successful `Result` values. |
| **DarkPeak.Functional.Http** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Http.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Http/) | Wraps `HttpClient` operations in `Result<T, Error>` for type-safe, exception-free HTTP communication. Supports JSON, string, stream, and byte array responses with per-request header customization. |
| **DarkPeak.Functional.AspNet** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.AspNet.svg)](https://www.nuget.org/packages/DarkPeak.Functional.AspNet/) | ASP.NET integration that converts `Result<T, Error>` to `IResult` and `ProblemDetails` for idiomatic minimal API error handling. |
| **DarkPeak.Functional.Redis** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Redis.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Redis/) | Redis distributed cache provider implementing `ICacheProvider<TKey, TValue>` for use with `Memoize` and `MemoizeResult`. |
| **DarkPeak.Functional.Dapper** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Dapper.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Dapper/) | Wraps Dapper queries and commands in `Result<T, Error>` with typed `DatabaseError` mapping and transaction support. |
| **DarkPeak.Functional.EntityFramework** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.EntityFramework.svg)](https://www.nuget.org/packages/DarkPeak.Functional.EntityFramework/) | Wraps EF Core operations in `Result<T, Error>` with typed errors for concurrency, save failures, and general database exceptions. |
| **DarkPeak.Functional.HealthChecks** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.HealthChecks.svg)](https://www.nuget.org/packages/DarkPeak.Functional.HealthChecks/) | ASP.NET Core health check implementations for `CircuitBreakerPolicy` and `ICacheProvider`, with fluent `IHealthChecksBuilder` registration. |
| **DarkPeak.Functional.Mediator** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Mediator.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Mediator/) | Mediator CQRS integration providing `IResultCommand`, `IResultQuery`, validation pipeline behavior, and exception handling that wraps responses in `Result<T, Error>`. |

Core types support exhaustive `Match` and switch expressions, LINQ query syntax where appropriate, and async APIs across the library.

## Example

```csharp
using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;

// Cache successful fetches for 5 minutes — failures are never cached
var fetchUser = MemoizeResult.FuncAsync<int, User, Error>(
    id => httpClient.GetResultAsync<User>($"/users/{id}"),
    opts => opts.WithExpiration(TimeSpan.FromMinutes(5)));

var fetchOrder = MemoizeResult.FuncAsync<int, Order, Error>(
    id => httpClient.GetResultAsync<Order>($"/orders/{id}"),
    opts => opts.WithExpiration(TimeSpan.FromMinutes(5)));

// Run both fetches concurrently, then chain the result
var summary = await fetchUser(42)
    .Join(fetchOrder(7))                                     // concurrent via Task.WhenAll
    .Map((user, order) => new Summary(user.Name, order.Total))
    .Tap(s => logger.LogInformation("Built summary for {Name}", s.Name))
    .TapError(err => logger.LogError("Failed: {Msg}", err.Message));
```

## Core Types

- `Option<T>` — explicit presence or absence instead of `null`
- `Result<T, TError>` — success/failure flows with typed errors
- `Either<TLeft, TRight>` — two equally valid branches
- `Validation<T, TError>` — error accumulation instead of short-circuiting

Each is a C# 15 `closed record`, so a switch over its cases is exhaustive without a discard arm:

```csharp
var message = result switch
{
    Success<User, Error>(var user) => $"Hello, {user.Name}",
    Failure<User, Error>(var error) => $"Failed: {error.Message}",
};
```

For a value that can be one of several unrelated types, declare a C# 15 `union` in your own code. See [`docs/articles/migrating-to-2.0.md`](docs/articles/migrating-to-2.0.md) for replacing `OneOf` and the other 2.0 changes.

All four types and the `Error` hierarchy serialize with `System.Text.Json` without setup, as `{"$type":"success","value":...}` and similar. See [`docs/articles/json-serialization.md`](docs/articles/json-serialization.md).

## Building

Requires the .NET 11 SDK.

```bash
dotnet build
dotnet test
```
