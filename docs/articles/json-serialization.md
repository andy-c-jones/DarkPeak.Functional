# JSON Serialization

`Option`, `Result`, `Either`, `Validation` and the `Error` types serialize with `System.Text.Json` without any setup. Every type uses the same shape: a `$type` discriminator naming the case, followed by its `value`, `error` or `errors`. That makes payloads safe to put in API responses, message queues, caches and event stores, and to read back with equal values.

```csharp
using System.Text.Json;
using DarkPeak.Functional;

var result = Result.Failure<User, Error>(new NotFoundError { Message = "User not found", ResourceId = "42" });

var json = JsonSerializer.Serialize(result, JsonSerializerOptions.Web);
// {"$type":"failure","error":{"$type":"notFound","resourceType":null,"resourceId":"42","message":"User not found","code":null,"metadata":null}}

var copy = JsonSerializer.Deserialize<Result<User, Error>>(json, JsonSerializerOptions.Web);
// copy == result
```

## Wire Format

The examples use `JsonSerializerDefaults.Web`. Property names follow your `PropertyNamingPolicy` (`Value` without a policy, `value` with camel case). Discriminator values are fixed and never follow the naming policy, so they stay stable as code changes.

| Type | Case | JSON |
|---|---|---|
| `Option<T>` | `Some(42)` | `{"$type":"some","value":42}` |
| | `Some<string?>(null)` | `{"$type":"some","value":null}` |
| | `None` | `{"$type":"none"}` |
| `Result<T, TError>` | `Success(42)` | `{"$type":"success","value":42}` |
| | `Failure(error)` | `{"$type":"failure","error":{"$type":"notFound",...}}` |
| `Either<TLeft, TRight>` | `Left("x")` | `{"$type":"left","value":"x"}` |
| | `Right(1)` | `{"$type":"right","value":1}` |
| `Validation<T, TError>` | `Valid(1)` | `{"$type":"valid","value":1}` |
| | `Invalid(errors)` | `{"$type":"invalid","errors":[{"$type":"validation",...}]}` |

`IsSome`, `IsSuccess` and the other computed properties are not written. A `null` value is always written, even with `DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull`, so `Some(null)` and `Success(null)` round-trip.

Serialize through the base type (`Result<T, TError>`, `Either<TLeft, TRight>`, `Validation<T, TError>`) or as `object`. The factory methods already return the base type. Serializing a variable declared as `Success<T, TError>`, `Left<TLeft, TRight>` or `Valid<T, TError>` writes the case without its `$type`. `Some<T>` and `None<T>` always write their discriminator.

The types work anywhere `System.Text.Json` is used: minimal API results, `HttpClient` JSON helpers, `RedisCacheProvider`, and properties of your own DTOs.

## Errors

The error types in the core package are registered automatically. Their discriminator is the type name without the `Error` suffix, in camel case:

| Error | Discriminator |
|---|---|
| `ValidationError` | `validation` |
| `NotFoundError` | `notFound` |
| `UnauthorizedError` | `unauthorized` |
| `ForbiddenError` | `forbidden` |
| `ConflictError` | `conflict` |
| `ExternalServiceError` | `externalService` |
| `BadRequestError` | `badRequest` |
| `InternalError` | `internal` |
| `TimeoutError` | `timeout` |
| `BulkheadRejectedError` | `bulkheadRejected` |
| `RateLimitError` | `rateLimit` |
| `CircuitBreakerOpenError` | `circuitBreakerOpen` |
| `UnrecognizedError` | `unrecognized` |

### Integration package errors

Each integration package registers its own error types with one call:

| Package | Call | Discriminators |
|---|---|---|
| `DarkPeak.Functional.Http` | `options.AddHttpErrorTypes()` | `http` (`HttpError`), `httpRequest` (`HttpRequestError`) |
| `DarkPeak.Functional.Dapper` | `options.AddDapperErrorTypes()` | `database` (`DatabaseError`) |
| `DarkPeak.Functional.EntityFramework` | `options.AddEntityFrameworkErrorTypes()` | `entityFramework`, `concurrency`, `saveChanges` |

### Your own errors

Register each error type with a stable discriminator. The discriminator outlives your code, so pick it once and keep it when you rename the type:

```csharp
using DarkPeak.Functional.Json;

public sealed record PaymentDeclinedError : Error
{
    public decimal Amount { get; init; }
}

var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
    .AddErrorType<PaymentDeclinedError>("paymentDeclined")
    .AddHttpErrorTypes();

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions
    .AddErrorType<PaymentDeclinedError>("paymentDeclined"));
```

`AddErrorType` registers the type on `Error` and on every non-sealed type between `Error` and your type. A `Result<Order, OrderError>` therefore works when `OrderError` is your own abstract base. Do not also add `[JsonDerivedType]` attributes for the same types.

Registration wraps `JsonSerializerOptions.TypeInfoResolver`. Call it after you configure the resolver, for example after adding a source-generated context.

### Writing an unregistered error

Writing an error type that has not been registered throws `NotSupportedException` (`Runtime type 'PaymentDeclinedError' is not supported by polymorphic type 'DarkPeak.Functional.Error'`). The writer owns its types, so a missing registration fails in its own tests instead of producing a payload no one can read.

### Reading an unknown error

Services and stored payloads change at different speeds. When a reader meets an error whose `$type` it does not know, or no `$type` at all, it reads an `UnrecognizedError` instead of failing:

```csharp
// {"$type":"failure","error":{"$type":"paymentDeclined","amount":12.5,"message":"Card declined","code":"DECLINED"}}
var result = JsonSerializer.Deserialize<Result<Order, Error>>(json, JsonSerializerOptions.Web);

var text = result switch
{
    Success<Order, Error>(var order) => $"Order {order.Id}",
    Failure<Order, Error>(UnrecognizedError error) => $"Unknown failure {error.Code}: {error.Message}",
    Failure<Order, Error>(var error) => error.Message,
};
```

The failure stays a failure. `Message`, `Code` and `Metadata` are kept, and the remaining properties (`amount` above) are kept in `AdditionalProperties`, a read-only `IReadOnlyDictionary<string, JsonElement>`. The original discriminator is not available, because `System.Text.Json` consumes it while choosing the type. Writing an `UnrecognizedError` back out uses the `unrecognized` discriminator and writes its additional properties beside `message` and `code`, at the level they were read from, so a service that only passes the error on does not lose them.

Like `Metadata`, `AdditionalProperties` cannot be changed once the error exists. An error you create keeps its own copy of the dictionary you assign, and each `JsonElement` is cloned, so changing that dictionary or disposing the `JsonDocument` the values came from does not affect the error.

This fallback only applies to `Error` itself. A payload declared as one of your own error bases, such as `OrderError`, must carry one of its registered discriminators.

## Compact Option

Some API contracts expect an optional field to be a plain value or `null`. `CompactOptionJsonConverter<T>` writes `Some(x)` as `x` and `None` as `null`, and reads them back:

```csharp
using System.Text.Json.Serialization;
using DarkPeak.Functional.Json;

public sealed record UserDto(
    string Name,
    [property: JsonConverter(typeof(CompactOptionJsonConverter<string>))] Option<string> MiddleName);

// {"name":"Ada","middleName":null}
```

To apply it to every option an options instance handles, add the factory:

```csharp
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    Converters = { new CompactOptionJsonConverterFactory() }
};
```

The compact form is lossy: `Some(null)` is written as `null` and reads back as `None`. A property that is missing from the JSON is not read at all, so give such properties a `None` default. Keep the default tagged form when values must round-trip exactly.

## Malformed Payloads

Every malformed payload throws `JsonException`, so one `catch` handles all of them:

- a missing `$type`, or one that is not recognized (discriminators are case-sensitive)
- a missing `value`, `error` or `errors`, or a `null` error
- `{"$type":"none"}` with a `value`, or `{"$type":"some"}` without one
- a value that is not a JSON object

`$type` must be the first property, as `System.Text.Json` requires for all metadata. Some stores reorder keys, such as PostgreSQL `jsonb`. To read from them, set `AllowOutOfOrderMetadataProperties = true`.

## Source Generation and Native AOT

All four types work through a source-generated `JsonSerializerContext`, including with reflection disabled. List the types you serialize and any registered error types. Also list each type held in an `Option`: the generator does not walk into `Option<T>` because a converter handles it, so `Option<Order>` needs `Order` listed or it throws `NotSupportedException` at run time:

```csharp
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Result<Option<Order>, Error>))]
[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(PaymentDeclinedError))]
internal partial class AppJsonContext : JsonSerializerContext;

var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { TypeInfoResolver = AppJsonContext.Default }
    .AddErrorType<PaymentDeclinedError>("paymentDeclined");

var typeInfo = (JsonTypeInfo<Result<Option<Order>, Error>>)options.GetTypeInfo(typeof(Result<Option<Order>, Error>));
var json = JsonSerializer.Serialize(result, typeInfo);
```

Get type information from `options`, as above, or pass `options` to `JsonSerializer`. The generated properties such as `AppJsonContext.Default.ResultOptionOrderError` bypass `AddErrorType`, and so does `new AppJsonContext(options)`, which replaces the options' resolver with the context. Writing a registered error through them throws `NotSupportedException`.

The built-in converters read nested values through the context, so they do not need runtime code generation. A native AOT application that serializes these types, including registered and unknown errors, publishes without trim or AOT warnings. `CompactOptionJsonConverterFactory` does need runtime code generation. In native AOT applications, apply `CompactOptionJsonConverter<T>` to individual properties or add it to `Converters` instead. Values in `Error.Metadata` are `object`, so a source-generated context must also list the types you store there.

## Equality After a Round Trip

Values made only of scalars, strings and nested functional types compare equal after a round trip. Records compare list and dictionary members by reference, so `Invalid.Errors`, `ValidationError.Errors`, `Error.Metadata` and EF `ConflictingEntries` hold equal contents but are not `==` to the originals. `Metadata` and `Errors` are copied when an error is created, so this is true even of two errors created from the same dictionary. `Metadata` values read back as `JsonElement`.
