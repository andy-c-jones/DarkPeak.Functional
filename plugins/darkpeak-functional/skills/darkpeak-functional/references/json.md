# JSON: System.Text.Json support for the functional types

Use whenever `Option`, `Result`, `Either`, `Validation` or `Error` values are written to or read from JSON: API responses, message queues, caches, event stores, DTOs. No setup is needed for the core types. Never write custom converters or DTO mappings for them.

Included in the core package `DarkPeak.Functional` (namespace `DarkPeak.Functional.Json`). Each integration package registers its own error types with one call: `AddHttpErrorTypes()` (`DarkPeak.Functional.Http`), `AddDapperErrorTypes()` (`DarkPeak.Functional.Dapper`), `AddEntityFrameworkErrorTypes()` (`DarkPeak.Functional.EntityFramework`). Full guide: `docs/articles/json-serialization.md` in the repository.

| Need | API | Notes |
|---|---|---|
| Serialize or read any functional type | `JsonSerializer.Serialize` and `Deserialize` with `Result<T, Error>`, `Option<T>`, `Either<L, R>`, `Validation<T, E>` | Every case is `{"$type":"success","value":...}`, `{"$type":"failure","error":{...}}`, `{"$type":"some","value":...}`, `{"$type":"none"}`, and similar. Discriminators are fixed and ignore the naming policy. Serialize through the base type, because a variable declared as `Success<T, E>` is written without its `$type`. |
| Register your own error | `options.AddErrorType<TError>("discriminator")` | Pick the discriminator once and keep it when the type is renamed. Registers on `Error` and every non-sealed type between `Error` and `TError`. Call it after the resolver is configured. Do not add `[JsonDerivedType]` for the same types. |
| Register integration errors | `AddHttpErrorTypes()`, `AddDapperErrorTypes()`, `AddEntityFrameworkErrorTypes()` | Without them writing an `HttpError`, `DatabaseError` or `SaveChangesError` throws `NotSupportedException`. |
| Minimal API and `HttpClient` helpers | `services.ConfigureHttpJsonOptions(o => o.SerializerOptions.AddErrorType<...>(...))` | Register custom errors on the options your endpoints and clients actually use. |
| Read an error from a newer or older service | `UnrecognizedError` | A missing or unknown `$type` on an `Error` reads as `UnrecognizedError`, which keeps `Message`, `Code`, `Metadata` and the rest in `AdditionalProperties`. The failure stays a `Failure`. |
| Option as a plain value or `null` | `CompactOptionJsonConverter<T>` on a property, or `CompactOptionJsonConverterFactory` in `Converters` | Lossy: `Some(null)` reads back as `None`. Give missing properties a `None` default. The factory needs runtime code generation, so use the per-property converter in native AOT. |
| Tagged Option converter | `OptionJsonConverter<T>` (registered by default), with `SomeJsonConverter<T>` and `NoneJsonConverter<T>` for the cases | Rarely referenced directly. |

```csharp
    public static JsonSerializerOptions Options { get; } =
        new JsonSerializerOptions(JsonSerializerDefaults.Web)
            .AddErrorType<PaymentDeclinedError>("paymentDeclined")
            .AddHttpErrorTypes()
            .AddDapperErrorTypes()
            .AddEntityFrameworkErrorTypes();
```

```csharp
    public static IServiceCollection AddJson(IServiceCollection services) =>
        services.ConfigureHttpJsonOptions(options => options.SerializerOptions
            .AddErrorType<PaymentDeclinedError>("paymentDeclined")
            .AddHttpErrorTypes());
```

```csharp
    public static string Describe(string json) =>
        JsonSerializer.Deserialize<Result<Order, Error>>(json, JsonSetup.Options) switch
        {
            Success<Order, Error>(var order) => $"Order {order.Id}",
            Failure<Order, Error>(UnrecognizedError error) => $"Unknown failure {error.Code}: {error.Message}",
            Failure<Order, Error>(var error) => error.Message,
            null => "Empty payload",
        };
```

```csharp
public sealed record UserDto(
    string Name,
    [property: JsonConverter(typeof(CompactOptionJsonConverter<string>))] Option<string> MiddleName);
```

```csharp
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Result<Option<Order>, Error>))]
[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(PaymentDeclinedError))]
internal partial class AppJsonContext : JsonSerializerContext;
```

```csharp
        new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = AppJsonContext.Default }
            .AddErrorType<PaymentDeclinedError>("paymentDeclined");
```

## Do not hand-roll

- `JsonConverter` classes or DTO mapping for `Option`, `Result`, `Either`, `Validation` or `Error`.
- A `$type` or `kind` string field on your own result envelope.
- `try/catch` with a fallback error for unknown error payloads: read `UnrecognizedError`.

## Gotchas

- Local `RateLimitError` is a core error (`$type` = `rateLimit`). Its optional `RetryAfter` round-trips without `AddErrorType`.

- Writing an unregistered error type throws `NotSupportedException`. Register every error you can write, and add a round-trip test for each.
- Reading uses the same registrations: a payload declared as your own error base (for example `OrderError`) must carry one of its registered discriminators. The `UnrecognizedError` fallback applies to `Error` itself only.
- `$type` must be the first property. For stores that reorder keys (PostgreSQL `jsonb`), set `AllowOutOfOrderMetadataProperties = true`.
- Every malformed payload throws `JsonException`, so one `catch` covers them.
- Source generation: list `Option<T>`'s `T` as its own `[JsonSerializable]`, and serialize through options built with `AddErrorType`, not the generated `Default.X` properties, which skip registrations.
- Records compare lists and dictionaries by reference, so `Error.Metadata`, `ValidationError.Errors` and `UnrecognizedError.AdditionalProperties` are equal in content but not `==` after a round trip. Each error copies them when it is created, so two errors built from the same dictionary are not `==` either.
- `UnrecognizedError.AdditionalProperties` is a read-only `IReadOnlyDictionary<string, JsonElement>?` with cloned values. Writing the error back puts those properties beside `message` and `code`, as they were read.

API index: `OptionJsonConverter`, `SomeJsonConverter`, `NoneJsonConverter`, `CompactOptionJsonConverter`, `CompactOptionJsonConverterFactory`, `JsonSerializerOptionsExtensions`, `AddErrorType`, `UnrecognizedError`, `AdditionalProperties`, `HttpJsonSerializerOptionsExtensions`, `AddHttpErrorTypes`, `DapperJsonSerializerOptionsExtensions`, `AddDapperErrorTypes`, `EntityFrameworkJsonSerializerOptionsExtensions`, `AddEntityFrameworkErrorTypes`
