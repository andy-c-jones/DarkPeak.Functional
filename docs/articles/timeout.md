# Timeout

`TimeoutPolicy` wraps async operations that return `Result<T, Error>` and returns a `TimeoutError` failure on timeout instead of throwing exceptions. It integrates seamlessly with other resilience policies and supports cancellation token threading. Create one with `TimeoutPolicy.Create()`.

## Basic Usage

```csharp
var timeout = TimeoutPolicy.Create()
    .WithTimeout(TimeSpan.FromSeconds(5));

var result = await timeout.ExecuteAsync(
    ct => httpClient.GetResultAsync<ApiResponse>("/api/data", cancellationToken: ct));
// Returns TimeoutError if operation takes longer than 5 seconds
```

## Builder API

Build timeout policies fluently:

```csharp
var timeout = TimeoutPolicy.Create()
    .WithTimeout(TimeSpan.FromSeconds(10))
    .WithTimeoutError(elapsed => new ExternalServiceError
    {
        Message = $"Operation timed out after {elapsed.TotalSeconds}s",
        ServiceName = "PaymentGateway"
    });

var result = await timeout.ExecuteAsync(
    ct => paymentService.ChargeAsync(request, ct));
```

### Policy Options

| Method | Description |
|--------|-------------|
| `WithTimeout(TimeSpan)` | Sets the maximum duration for the operation (must be greater than zero) |
| `WithTimeoutError(Func<TimeSpan, Error>)` | Sets a custom error factory to create the timeout error. Receives the elapsed time. |

## TimeoutError

When a timeout occurs, a `TimeoutError` is returned with details about the timeout:

```csharp
var result = await timeout.ExecuteAsync(ct => SlowOperationAsync(ct));

result.TapError(error =>
{
    if (error is TimeoutError timeoutError)
    {
        logger.LogWarning(
            "Operation timed out. Allowed: {Timeout}, Elapsed: {Elapsed}",
            timeoutError.Timeout,
            timeoutError.Elapsed);
    }
});
```

The `TimeoutError` type includes:
- `Message` — Human-readable description
- `Timeout` — The configured timeout duration
- `Elapsed` — The actual time elapsed when timeout occurred

## Custom Timeout Errors

Use a custom error type instead of the default `TimeoutError`:

```csharp
var timeout = TimeoutPolicy.Create()
    .WithTimeout(TimeSpan.FromSeconds(5))
    .WithTimeoutError(elapsed => new ExternalServiceError
    {
        Message = $"Payment gateway timeout after {elapsed.TotalSeconds:F2}s",
        ServiceName = "PaymentGateway",
        InnerMessage = "Request took too long to complete"
    });
```

## Cancellation Token Threading

The timeout policy properly threads cancellation tokens through to the wrapped operation:

```csharp
var timeout = TimeoutPolicy.Create()
    .WithTimeout(TimeSpan.FromSeconds(10));

var cts = new CancellationTokenSource();

var result = await timeout.ExecuteAsync(
    // ct is cancelled when the timeout is reached
    ct => httpClient.GetResultAsync<Data>("/api/data", cancellationToken: ct),
    cts.Token);

// External cancellation via cts.Token is also respected
```

If the operation is cancelled externally (not by the timeout), an `OperationCanceledException` is thrown as expected, rather than returning a `TimeoutError`.

## Plain Value Overload

For operations that don't already return `Result<T, Error>`, use the plain value overload:

```csharp
var timeout = TimeoutPolicy.Create()
    .WithTimeout(TimeSpan.FromSeconds(5));

// The plain value is wrapped in Success automatically
var result = await timeout.ExecuteAsync(ct => File.ReadAllTextAsync("data.json", ct));
// Returns Success<string> or Failure with TimeoutError
```

## Error Type

Operations must return `Result<T, Error>`, because the policy adds its own `TimeoutError`. Widen an operation that returns a narrower error first. Passing it unchanged is a compile error, not an `InvalidCastException` when the timeout expires:

```csharp
// FindOrderAsync returns Task<Result<Order, NotFoundError>>
Result<Order, Error> order = await timeout.ExecuteAsync(ct => FindOrderAsync(id, ct).MapError(error => (Error)error));
```

## Real-World Example

Using the `DarkPeak.Functional.Http` extensions, HTTP calls already return `Result<T, Error>`:

```csharp
public class ApiClient
{
    private readonly HttpClient _httpClient;
    private readonly TimeoutPolicy _timeout;

    public ApiClient(HttpClient httpClient)
    {
        _httpClient = httpClient;
        _timeout = TimeoutPolicy.Create()
            .WithTimeout(TimeSpan.FromSeconds(30))
            .WithTimeoutError(elapsed => new ExternalServiceError
            {
                Message = $"API call timed out after {elapsed.TotalSeconds:F1}s",
                ServiceName = "ExternalAPI"
            });
    }

    public async Task<Result<Order, Error>> GetOrderAsync(string orderId, CancellationToken ct = default)
    {
        return await _timeout.ExecuteAsync(
            ct => _httpClient.GetResultAsync<Order>($"/api/orders/{orderId}", cancellationToken: ct),
            ct);
    }
}
```

## Composition with Retry

Timeout policies work seamlessly with retry:

```csharp
var retry = Retry.WithMaxAttempts(3)
    .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(200)));

var timeout = TimeoutPolicy.Create()
    .WithTimeout(TimeSpan.FromSeconds(5));

// Each retry attempt has a 5-second timeout
var result = await retry.ExecuteAsync(ct =>
    timeout.ExecuteAsync(
        ct => httpClient.GetResultAsync<Data>("/api/data", cancellationToken: ct),
        ct));
```

Or use `ResiliencePolicy` for cleaner composition:

```csharp
var policy = ResiliencePolicy.Create<Error>()
    .WithTimeout(TimeSpan.FromSeconds(30))              // overall timeout
    .WithRetry(r => r
        .WithMaxAttempts(3)
        .WithBackoff(Backoff.Exponential(TimeSpan.FromMilliseconds(200)))
        .WithTimeout(TimeSpan.FromSeconds(5)))          // per-attempt timeout
    .Build();

var result = await policy.ExecuteAsync(
    ct => httpClient.GetResultAsync<Data>("/api/data", cancellationToken: ct));
```

## Best Practices

### Choose Appropriate Timeouts

```csharp
// Short timeout for local services
var localTimeout = TimeoutPolicy.Create()
    .WithTimeout(TimeSpan.FromSeconds(1));

// Longer timeout for external APIs
var externalTimeout = TimeoutPolicy.Create()
    .WithTimeout(TimeSpan.FromSeconds(30));

// Very long timeout for batch operations
var batchTimeout = TimeoutPolicy.Create()
    .WithTimeout(TimeSpan.FromMinutes(5));
```

### Timeout Error Handling

```csharp
var result = await timeout.ExecuteAsync(operation);

var data = result.Match(
    success: data => data,
    failure: error =>
    {
        if (error is TimeoutError timeoutError)
        {
            // Log timeout with details
            logger.LogWarning(
                "Timeout after {Elapsed}ms (limit: {Limit}ms)",
                timeoutError.Elapsed?.TotalMilliseconds,
                timeoutError.Timeout?.TotalMilliseconds);
        }

        // Fall back to cached data for timeouts and other errors
        return GetCachedData();
    });
```

### Timeout with Circuit Breaker

Timeouts can trigger circuit breakers:

```csharp
var breaker = CircuitBreaker.WithFailureThreshold(5)
    .WithResetTimeout(TimeSpan.FromMinutes(1))
    .WithBreakWhen(error => error is TimeoutError or ExternalServiceError);

var timeout = TimeoutPolicy.Create()
    .WithTimeout(TimeSpan.FromSeconds(10));

var result = await breaker.ExecuteAsync(ct =>
    timeout.ExecuteAsync(
        ct => httpClient.GetResultAsync<Data>("/api/data", cancellationToken: ct),
        ct));
```

## Thread Safety

Timeout policies are stateless and thread-safe. A single `TimeoutPolicy` instance can be safely shared across multiple threads and concurrent calls to `ExecuteAsync`.

## See Also

- [Retry](retry.md) — Retry failed operations with backoff
- [Circuit Breaker](circuit-breaker.md) — Prevent cascading failures
- [Bulkhead](bulkhead.md) — Limit concurrency to protect resources
- [Resilience Policy](resilience-policy.md) — Compose all resilience policies
- [OpenTelemetry](telemetry.md) — The `timeout` span and `darkpeak.functional.timeout.expirations` metric
