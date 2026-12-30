# HTTP client extensions

Use when calling an HTTP API and you want `Result<T, Error>` instead of `HttpResponseMessage`, `EnsureSuccessStatusCode` and try/catch. Extension methods on `HttpClient`.

Add: `dotnet add package DarkPeak.Functional.Http`

| Need | API | Notes |
|---|---|---|
| GET JSON | `GetResultAsync<T>(uri, options, cancellationToken)` | `Result<T, Error>`. `options` defaults to `JsonSerializerOptions.Web` (camelCase, case-insensitive), like `ReadFromJsonAsync`; pass options only to change that |
| POST/PUT/PATCH JSON | `PostResultAsync<T>(uri, content)`, `PutResultAsync<T>`, `PatchResultAsync<T>` | `content` is an `object`, serialized as JSON (camelCase unless you pass `options`). Response body is deserialized to `T` |
| DELETE | `DeleteResultAsync(uri)` / `DeleteResultAsync<T>(uri)` | Non-generic returns `Result<Unit, Error>`; generic deserializes the body |
| Per-request headers | Overload with `Action<HttpRequestMessage> configure` after the uri/content | Exists on every Get/Post/Put/Patch/Delete/GetString/GetStream/GetBytes method |
| Custom request | `SendResultAsync<T>(request)` / `SendResultAsync(request)` | No `configure` overload (build the `HttpRequestMessage` yourself). Non-generic returns `Result<Unit, Error>` |
| Plain text, XML, HTML | `GetStringResultAsync(uri)` | `Result<string, Error>` |
| Binary | `GetBytesResultAsync(uri)` | `Result<byte[], Error>` |
| Streaming | `GetStreamResultAsync(uri)` | `Result<Stream, Error>` using `ResponseHeadersRead`; caller disposes the stream |
| Two calls at once | `Join` from `DarkPeak.Functional.Extensions` | Returns `Result<(T1, T2), Error>`; see Gotchas |
| Handle errors | `switch` on `Error` | `HttpError`, `HttpRequestError` and the core error types below |

Status code to error: 400 `BadRequestError`, 401 `UnauthorizedError`, 403 `ForbiddenError`, 404 `NotFoundError`, 409 `ConflictError`, 422 `ValidationError`, 5xx `ExternalServiceError`, any other non-success `HttpError` (`StatusCode`, `ReasonPhrase`, `ResponseBody`). `Message` is the response body; when the body is empty, whitespace or unreadable it falls back to the reason phrase, then the standard status text (`Not Found`), then `HTTP 418 with no response body or reason phrase.`, so it is never blank. `Code` is the numeric status as a string. `HttpError.ResponseBody`, `HttpError.ReasonPhrase` and `ExternalServiceError.InnerMessage` are the raw values (possibly empty or `null`). `HttpRequestError` is a transport failure (`ExceptionType` holds the exception name).

```csharp
// Without options the helpers use JsonSerializerOptions.Web: camelCase bodies, case-insensitive reads.
public Task<Result<Product, Error>> GetProductAsync(string id, CancellationToken cancellationToken) =>
    http.GetResultAsync<Product>($"/products/{id}", cancellationToken: cancellationToken);

public Task<Result<Stock, Error>> GetStockAsync(string id, CancellationToken cancellationToken) =>
    http.GetResultAsync<Stock>($"/stock/{id}", cancellationToken: cancellationToken);

// The configure callback sets per-request headers; SendResultAsync has no configure overload.
public Task<Result<Product, Error>> CreateProductAsync(
    NewProduct product, string token, CancellationToken cancellationToken) =>
    http.PostResultAsync<Product>(
        "/products",
        product,
        request => request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token),
        cancellationToken: cancellationToken);
```

```csharp
// Join runs both requests concurrently and returns the first failure as soon as it arrives.
public Task<Result<Listing, Error>> GetListingAsync(string id, CancellationToken cancellationToken) =>
    GetProductAsync(id, cancellationToken)
        .Join(GetStockAsync(id, cancellationToken))
        .Map(pair => new Listing(pair.Item1, pair.Item2));
```

```csharp
public static string Describe(Error error) => error switch
{
    NotFoundError => "No such product",
    UnauthorizedError or ForbiddenError => "Not allowed to use the catalog",
    ExternalServiceError or HttpRequestError => "The catalog is unavailable",
    HttpError http => $"Unexpected status {(int)http.StatusCode}",
    Error other => other.Message,
};
```

## Do not hand-roll

- `try { await client.GetFromJsonAsync<T>(...) } catch (HttpRequestException)`; use `GetResultAsync<T>`.
- `response.IsSuccessStatusCode` checks and manual mapping of status codes to errors.
- `response.Content.ReadAsStringAsync()` / `ReadAsByteArrayAsync()`; use `GetStringResultAsync` / `GetBytesResultAsync`.
- A loop or sequential awaits that call several endpoints and merge failures; use `Join` (or `Traverse`/`Sequence` for collections).

## Gotchas

- A remote 429 is an `HttpError` with status and response body, not the local policy's `RateLimitError`.
- Positional arguments after the uri are `options` then `cancellationToken` (and `configure` before `options` in the overloads that have it), so pass a token alone by name: `GetResultAsync<T>(uri, cancellationToken: ct)`. `GetResultAsync<T>(uri, ct)` does not compile.
- Only `HttpRequestException` and `TaskCanceledException` become `HttpRequestError`; that includes cancellation by the caller. A `JsonException` from a malformed body is not caught and propagates.
- A 2xx response whose body deserializes to null returns `HttpError` with the message `Response body deserialized to null.`.
- `ExternalServiceError` from a 5xx also sets `InnerMessage`. Retry and circuit-break on it with the resilience policies, not by catching.
- The task `Join` starts from tasks that are already running. It returns the first failure as soon as that task completes, without waiting for the others (argument order only decides between tasks that had already finished), and it does not cancel them: they keep running, and an exception they throw later is observed (no `UnobservedTaskException`) but never reported. Cancel the token you passed them if they should stop.
- `HttpRequestError` clashes with `System.Net.Http.HttpRequestError` when `System.Net.Http` is imported (implicit usings). Add `using HttpRequestError = DarkPeak.Functional.Http.HttpRequestError;`.
- The switch needs the final `Error other =>` arm because `Error` is open; do not use `_`.

API index: `HttpClientExtensions`, `HttpError`, `HttpRequestError`, `GetResultAsync`, `PostResultAsync`, `PutResultAsync`, `PatchResultAsync`, `DeleteResultAsync`, `SendResultAsync`, `GetStringResultAsync`, `GetStreamResultAsync`, `GetBytesResultAsync`
