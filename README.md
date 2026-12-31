# DarkPeak.Functional

[![CI](https://github.com/andy-c-jones/DarkPeak.Functional/actions/workflows/ci.yml/badge.svg)](https://github.com/andy-c-jones/DarkPeak.Functional/actions/workflows/ci.yml)

A functional programming library for .NET 11 providing monadic types and railway-oriented programming patterns.

> **2.0 is a breaking release.** It requires .NET 11 (C# 15), makes `Option`, `Result`, `Validation` and `Either` closed hierarchies, and removes `OneOf` in favour of C# 15 unions. Projects on .NET 10 should stay on 1.x. See [Migrating to 2.0](docs/articles/migrating-to-2.0.md).

## Agent skill for strictly functional C# (opt-in)

This repository is also a plugin marketplace with one plugin, `darkpeak-functional`, that makes AI coding agents (GitHub Copilot, Claude Code) write C# in an extremely functional style on top of these libraries: immutable records, C# 15 unions and closed hierarchies, LINQ over loops, `Option` instead of `null`, `Result` and `Validation` instead of exceptions, and the resilience, caching, HTTP, database, CQRS and object storage packages instead of hand-rolled helpers.

> **Warning: the skill triggers on all C# writing.** It is not limited to DarkPeak or to requests that mention functional programming. Wherever it is installed, your agent loads it whenever it writes, edits, refactors, tests or reviews C#. **Install it only if you want all the C# your agents write to be in this extremely functional style.** It also:
>
> - **enforces a strictly functional style**: no mutable types or setters, no `null` for "missing", no exceptions for expected failures, and LINQ and pattern matching instead of loops and mutation. Untouched code is left alone;
> - **may add package references**: `DarkPeak.Functional` the first time a .NET 11 project needs `Option`, `Result` or `Validation`, and an integration package only when it replaces hand-written code. It says so in its summary, and adds nothing when your repository instructions or you forbid new dependencies;
> - **needs .NET 11 (C# 15) for the full style**: on .NET 10 or earlier it applies the style rules only and adds no 2.x packages.

Install it for GitHub Copilot CLI:

```bash
copilot plugin marketplace add andy-c-jones/DarkPeak.Functional
copilot plugin install darkpeak-functional@darkpeak-functional
```

For Claude Code, run these in a session (or as `claude plugin ...` in your shell):

```text
/plugin marketplace add andy-c-jones/DarkPeak.Functional
/plugin install darkpeak-functional@darkpeak-functional
```

For VS Code, run **Chat: Open Customizations**, choose **Browse** then **Configure Marketplaces** then **Add Marketplace**, enter `andy-c-jones/DarkPeak.Functional`, and install `darkpeak-functional`. You can also add `"andy-c-jones/DarkPeak.Functional"` to the `chat.plugins.marketplaces` setting. VS Code also picks up plugins that you installed with the Copilot CLI.

To turn it off or remove it:

| Host | Disable | Uninstall |
|------|---------|-----------|
| Copilot CLI | `copilot plugin disable darkpeak-functional` | `copilot plugin uninstall darkpeak-functional`, then `copilot plugin marketplace remove darkpeak-functional` |
| Claude Code | `/plugin disable darkpeak-functional@darkpeak-functional` | `/plugin uninstall darkpeak-functional@darkpeak-functional`, then `/plugin marketplace remove darkpeak-functional` |
| VS Code | Disable it on the **Plugins** page of the Agent Customizations editor (per workspace is possible) | **Uninstall** on the same page |

If your agent does not load the skill by itself, start with "For any C# work, load the darkpeak-functional skill first", or put that sentence in `AGENTS.md`. The skill, its references and how it is maintained are described in [plugins/darkpeak-functional](https://github.com/andy-c-jones/DarkPeak.Functional/tree/main/plugins/darkpeak-functional).

This repository enables the plugin for itself in `.github/copilot/settings.json`, so Copilot sessions in a trusted checkout use the skill too. Repository instructions override it here, and packages are referenced as projects.

## Packages

| Package | Version | Description |
|---------|---------|-------------|
| **DarkPeak.Functional** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.svg)](https://www.nuget.org/packages/DarkPeak.Functional/) | Core library providing monadic types (`Option`, `Result`, `Either`, `Validation`) as C# 15 closed records, `IAsyncEnumerable` functional extensions, retry, circuit breaker, [rate limiting](docs/articles/rate-limiting.md), timeout, bulkhead, memoization with TTL/LRU and `MemoizeResult` for successful `Result` values. |
| **DarkPeak.Functional.DependencyInjection** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.DependencyInjection.svg)](https://www.nuget.org/packages/DarkPeak.Functional.DependencyInjection/) | Keyed singleton named resilience policies, startup-validated `IOptions` binding and explicit memoized function registration. See [Dependency Injection](docs/articles/dependency-injection.md). |
| **DarkPeak.Functional.Http** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Http.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Http/) | Wraps `HttpClient` operations in `Result<T, Error>` for type-safe, exception-free HTTP communication. Supports JSON, string, stream, and byte array responses with per-request header customization. |
| **DarkPeak.Functional.AspNet** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.AspNet.svg)](https://www.nuget.org/packages/DarkPeak.Functional.AspNet/) | ASP.NET integration that converts `Result<T, Error>` to `IResult` and `ProblemDetails` for idiomatic minimal API error handling. |
| **DarkPeak.Functional.Redis** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Redis.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Redis/) | Redis distributed cache provider implementing `ICacheProvider<TKey, TValue>` for use with `Memoize` and `MemoizeResult`. |
| **DarkPeak.Functional.Dapper** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Dapper.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Dapper/) | Wraps Dapper queries and commands in `Result<T, Error>` with typed `DatabaseError` mapping and transaction support. |
| **DarkPeak.Functional.EntityFramework** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.EntityFramework.svg)](https://www.nuget.org/packages/DarkPeak.Functional.EntityFramework/) | Wraps EF Core operations in `Result<T, Error>` with typed errors for concurrency, save failures, and general database exceptions. |
| **DarkPeak.Functional.HealthChecks** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.HealthChecks.svg)](https://www.nuget.org/packages/DarkPeak.Functional.HealthChecks/) | ASP.NET Core health check implementations for `CircuitBreakerPolicy` and `ICacheProvider`, with fluent `IHealthChecksBuilder` registration. |
| **DarkPeak.Functional.Logging** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Logging.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Logging/) | `ILogger` integration: `LogOnFailure`, `LogOnNone` and `LogOnInvalid` helpers for `Result`, `Option` and `Validation`, and `WithLogging` for retry, circuit breaker, rate limit and bulkhead policies and for pipeline steps and memoized caches. |
| **DarkPeak.Functional.Mediator** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Mediator.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Mediator/) | Mediator CQRS integration providing `IResultCommand`, `IResultQuery`, validation pipeline behavior, exception handling that wraps responses in `Result<T, Error>`, and a telemetry behavior that adds a span, a duration histogram and logging to every Result-returning request. |
| **DarkPeak.Functional.Storage** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Storage.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Storage/) | [Object storage](docs/articles/storage.md): one small key-based `IObjectStore` with streaming reads and writes, atomic create-only, typed errors and telemetry, plus a native local file system store. |
| **DarkPeak.Functional.Storage.AzureBlobs** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Storage.AzureBlobs.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Storage.AzureBlobs/) | Azure Blob Storage implementation of `IObjectStore` built on `Azure.Storage.Blobs`, with block uploads and `If-None-Match` create-only. |
| **DarkPeak.Functional.Storage.S3** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Storage.S3.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Storage.S3/) | Amazon S3 implementation of `IObjectStore` built on `AWSSDK.S3`, with multipart uploads and conditional create-only. |
| **DarkPeak.Functional.OpenTelemetry** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.OpenTelemetry.svg)](https://www.nuget.org/packages/DarkPeak.Functional.OpenTelemetry/) | OpenTelemetry setup helpers: `WithDarkPeakFunctional()` and `AddDarkPeakFunctional()` subscribe the OpenTelemetry builders to the metrics and traces emitted by DarkPeak.Functional, without calling `AddMeter` and `AddSource` by hand. Depends on the OpenTelemetry API, not the SDK. |
| **DarkPeak.Functional.Messaging.Abstractions** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Messaging.Abstractions.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Messaging.Abstractions/) | [Messaging](docs/articles/messaging.md) contracts: `IMessageHandler<T>`, `IMessagePublisher`, `MessageContext`, the `MessagingError` types and the transport and outbox-store interfaces that providers compile against. |
| **DarkPeak.Functional.Messaging** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Messaging.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Messaging/) | The messaging runtime: hosted consumers that turn a `Result` into acknowledge, retry or dead-letter, publishing, [request/reply and dead-letter replay](docs/articles/messaging-request-reply.md), ordered and batch consumers, several message types per queue, retry and circuit breaker integration, telemetry, and an in-memory transport for tests. |
| **DarkPeak.Functional.Messaging.RabbitMQ**, **.Kafka**, **.AzureServiceBus**, **.AmazonSqs** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Messaging.RabbitMQ.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Messaging.RabbitMQ/) | Broker [providers](docs/articles/messaging-providers.md) for the messaging runtime: RabbitMQ (`UseRabbitMQ`), Kafka (`UseKafka`), Azure Service Bus (`UseAzureServiceBus`) and Amazon SQS (`UseAmazonSqs`). |
| **DarkPeak.Functional.Messaging.Dapper**, **.EntityFramework** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Messaging.Dapper.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Messaging.Dapper/) | The [transactional outbox and inbox](docs/articles/messaging-outbox.md) on PostgreSQL (Dapper) and on PostgreSQL or SQLite (EF Core), built on `ExecuteInTransactionAsync`. |
| **DarkPeak.Functional.Messaging.HealthChecks**, **.AspNet** | [![NuGet](https://img.shields.io/nuget/v/DarkPeak.Functional.Messaging.HealthChecks.svg)](https://www.nuget.org/packages/DarkPeak.Functional.Messaging.HealthChecks/) | Consumer [health checks](docs/articles/messaging-operations.md), and authorization-protected HTTP endpoints to pause and resume consumers and replay dead letters. |

Core types support exhaustive `Match` and switch expressions, LINQ query syntax where appropriate, and async APIs across the library.

Use [`DarkPeak.Functional.DependencyInjection`](docs/articles/dependency-injection.md) for named policy registration, configuration binding and explicit memoized delegates. HTTP, Redis and health-check registration extensions live in their respective integration packages.

Core uses `System.Threading.RateLimiting` (7.0.0 or later) for in-process fixed windows, sliding windows and token buckets. No ASP.NET runtime is required.

The core package also emits OpenTelemetry-compatible metrics and traces for the resilience policies, pipelines and memoized function caches using only the .NET `Meter` and `ActivitySource` APIs. There is no OpenTelemetry dependency in core: call `AddDarkPeakFunctional()` from `DarkPeak.Functional.OpenTelemetry`, or subscribe by name with `AddMeter(FunctionalTelemetry.MeterName)` and `AddSource(FunctionalTelemetry.ActivitySourceName)`. See the [OpenTelemetry article](docs/articles/telemetry.md).

## Example

```csharp
using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;
using DarkPeak.Functional.Http;

// Cache successful fetches for 5 minutes — failures are never cached
var fetchUser = MemoizeResult.FuncAsync<int, User, Error>(
    id => httpClient.GetResultAsync<User>($"/users/{id}"),
    opts => opts.WithExpiration(TimeSpan.FromMinutes(5)));

var fetchOrder = MemoizeResult.FuncAsync<int, Order, Error>(
    id => httpClient.GetResultAsync<Order>($"/orders/{id}"),
    opts => opts.WithExpiration(TimeSpan.FromMinutes(5)));

// Run both fetches concurrently; Join returns the first failure without waiting for the other fetch
var summary = await fetchUser(42)
    .Join(fetchOrder(7))                                     // Result<(User, Order), Error>
    .Map(pair => new Summary(pair.Item1.Name, pair.Item2.Total))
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
