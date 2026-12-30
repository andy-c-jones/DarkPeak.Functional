using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;
using DarkPeak.Functional.Logging;
using DarkPeak.Functional.OpenTelemetry;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;

namespace Examples.Observability;

public sealed record Account(string Id, string Email);

public sealed record SignUp(string Email, int Age);

// Log where a failure is handled. Each call returns its input unchanged, so the chain carries on.
public sealed class AccountService(ILogger<AccountService> logger)
{
    public Task<Result<Account, Error>> LoadAsync(string id, Func<string, Task<Result<Account, Error>>> fetch) =>
        fetch(id).LogOnFailure(logger, "Loading account {AccountId} failed", id);

    public Option<Account> Find(IEnumerable<Account> accounts, string id) =>
        accounts.FirstOrNone(account => account.Id == id)
            .LogOnNone(logger, "No account {AccountId}", id);

    public Validation<SignUp, ValidationError> Check(Validation<SignUp, ValidationError> validated) =>
        validated.LogOnInvalid(logger, LogLevel.Information, "Sign-up rejected");
}

// WithLogging adds to the policy's own hooks; any OnRetry, OnStateChange or OnRejected callback you set still runs.
public static class LoggedPolicies
{
    public static RetryPolicy Retrying(ILogger logger) =>
        Retry.WithMaxAttempts(3)
            .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(200)))
            .WithRetryWhen(error => error is ExternalServiceError or TimeoutError)
            .WithLogging(logger);

    public static CircuitBreakerPolicy Breaker(ILogger logger) =>
        CircuitBreaker.WithFailureThreshold(5).WithLogging(logger);

    public static BulkheadPolicy Limiter(ILogger logger) =>
        Bulkhead.WithMaxConcurrency(8).WithMaxQueueSize(16).WithLogging(logger);

    // Inside a composite, log through each policy's builder.
    public static ResiliencePolicy<Error> Composite(ILogger logger) =>
        ResiliencePolicy.Create<Error>()
            .WithRetry(retry => retry
                .WithMaxAttempts(3)
                .WithRetryWhen(error => error is ExternalServiceError)
                .WithLogging(logger))
            .WithCircuitBreaker(breaker => breaker.WithFailureThreshold(5).WithLogging(logger))
            .WithBulkhead(bulkhead => bulkhead.WithMaxConcurrency(8).WithLogging(logger))
            .Build();
}

public static class LoggedPipelines
{
    static Result<int, Error> Parse(string input) =>
        int.TryParse(input, out var number)
            ? number
            : new ValidationError { Message = "Not a number" };

    // Names are fixed values: they become log properties, span names and metric tags.
    public static Func<string, Result<int, Error>> Import(ILogger logger) =>
        Pipeline.Create<string, Error>("import")
            .WithLogging(logger)
            .Then("parse", input => Parse(input))
            .Then("double", number => number * 2)
            .Build();
}

public static class LoggedCaches
{
    // Name the cache so hits, misses and evictions are labelled. Keys and values are never logged.
    public static Func<string, Task<Result<Account, Error>>> Accounts(
        Func<string, Task<Result<Account, Error>>> load, ILogger logger) =>
        MemoizeResult.FuncAsync<string, Account, Error>(
            load,
            options => options
                .WithName("accounts")
                .WithMaxSize(1_000)
                .WithExpiration(TimeSpan.FromMinutes(10))
                .WithLogging(logger));
}

public static class Telemetry
{
    // One meter and one activity source, both named "DarkPeak.Functional", for everything the library emits.
    public static string[] Names { get; } = [FunctionalTelemetry.MeterName, FunctionalTelemetry.ActivitySourceName];

    // For a host that already uses OpenTelemetry. Works before or after WithMetrics and WithTracing.
    public static IOpenTelemetryBuilder Subscribe(IOpenTelemetryBuilder builder) =>
        builder.WithDarkPeakFunctional();

    // Or one signal at a time.
    public static MeterProviderBuilder Metrics(MeterProviderBuilder builder) =>
        builder.AddDarkPeakFunctional();

    public static TracerProviderBuilder Tracing(TracerProviderBuilder builder) =>
        builder.AddDarkPeakFunctional();

    // Mark the current span as failed when your own code returns a failure. The message is not recorded.
    public static Task<Result<Account, Error>> Traced(Task<Result<Account, Error>> lookup) =>
        lookup.RecordFailure();
}
