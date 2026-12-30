# API Reference

Browse the full API documentation for DarkPeak.Functional, generated from XML documentation comments in the source code.

## Namespaces

- **DarkPeak.Functional** — Core monadic types: `Option<T>`, `Result<T, TError>`, `Either<TLeft, TRight>`, `Validation<T, TError>`, error types, resilience policies (retry, circuit breaker, timeout, bulkhead), memoization, and the `FunctionalTelemetry` names for OpenTelemetry-compatible metrics and traces.
- **DarkPeak.Functional.Extensions** — Extension methods for type conversions, LINQ-style operations on collections, fluent async chaining via `Task<T>` extensions, and `RecordError`/`RecordFailure` for recording failed results on an `Activity`.
- **DarkPeak.Functional.Http** — `HttpClient` extensions that return `Result<T, Error>`, plus `HttpError` and `HttpRequestError`.
- **DarkPeak.Functional.AspNet** — Converts `Result<T, Error>` to `IResult` and `ProblemDetails`.
- **DarkPeak.Functional.Redis** — Redis distributed cache provider for `Memoize` and `MemoizeResult`.
- **DarkPeak.Functional.Dapper** — Dapper query and execute extensions that return `Result<T, Error>`, with transaction support and `DatabaseError`.
- **DarkPeak.Functional.EntityFramework** — EF Core `DbContext` extensions that return `Result<T, Error>`, with transaction support and typed errors.
- **DarkPeak.Functional.HealthChecks** — `IHealthCheck` implementations for circuit breakers and cache providers, with `IHealthChecksBuilder` registration.
- **DarkPeak.Functional.Logging** — `ILogger` helpers for `Result`, `Option` and `Validation`, and `WithLogging` for the resilience policies.
- **DarkPeak.Functional.Mediator** — `Result<T, Error>` integration for the [Mediator](https://github.com/martinothamar/Mediator) library: result command and query interfaces, validation, exception and telemetry pipeline behaviors, and `ISender` extensions.
- **DarkPeak.Functional.OpenTelemetry** — `AddDarkPeakFunctional` and `WithDarkPeakFunctional` extensions that subscribe the OpenTelemetry metrics and tracing builders to the DarkPeak.Functional meter and activity source.
