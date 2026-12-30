# Core types: Option, Result, Validation, Either, Unit, Error

Use when: a value may be missing (Option), an operation can fail in an expected way (Result), several independent checks must all report (Validation), or there are two legitimate outcomes (Either). Namespaces: `DarkPeak.Functional` (types and factories) and `DarkPeak.Functional.Extensions` (conversions, collection operations, Task chaining). All are `closed record` hierarchies, so a switch over their cases needs no `_` arm.

| Need | Type and cases | Create | Notes |
|---|---|---|---|
| Missing value instead of `null` | `Option<T>`: `Some`, `None` | `Option.Some`, `Option.None<T>()`, `Option.From` (class or struct), `Option.Try`, `Option.TryAsync`, `Option.TryParse<T>` (`IParsable<T>`) | Implicit conversion `T` to `Option<T>`. Implements `IEnumerable<T>` and LINQ (`Select`, `SelectMany`, `Where`) |
| Expected failure with a typed error | `Result<T, TError>`: `Success`, `Failure` (TError : Error) | `Result.Success`, `Result.Failure`, implicit from `T` and from the error | Use `Result<T, Error>` unless one specific error type is meant. LINQ: `Select`, `SelectMany` (no `Where`) |
| Report every problem at once | `Validation<T, TError>`: `Valid`, `Invalid` (many errors) | `Validation.Valid`, `Validation.Invalid` (one error or a list) | `Bind` still short-circuits; accumulate with `ZipWith`, `Apply`, `Join`, `Traverse`, `Sequence` |
| Two valid branches, no success bias | `Either<TLeft, TRight>`: `Left`, `Right` | `Either.Left`, `Either.Right`, implicit conversions | `Bind` and LINQ run over the right side. Prefer `Result` when one side is an error |
| No value to return | `Unit` (a `readonly record struct`) | `Unit.Value` | `Result<Unit, Error>` for delete or command operations |

Common operations (same names on every type): `Map`, `Bind`, `Match` (named lambdas: `some`/`none`, `success`/`failure`, `valid`/`invalid`, `left`/`right`), `Tap`, `GetValueOrDefault`, `GetValueOrThrow` (escape hatch), `OrElse`, and `Async` variants (`MapAsync`, `BindAsync`, `MatchAsync`). Extra: `Filter` and `TapNone` on Option, `MapError` and `TapError` on Result, `TapInvalid` on Validation, `MapLeft`, `MapRight`, `IfLeft`, `IfRight`, `Swap` on Either.

## Option

```csharp
public static class Lookups
{
    public static Option<User> FindByEmail(IEnumerable<User> users, string email) =>
        users.FirstOrNone(user => user.Email == email);

    public static Option<string> PreferredName(IReadOnlyDictionary<string, string> profile) =>
        profile.TryGetValueAsOption("displayName").OrElse(profile.TryGetValueAsOption("name"));

    public static Option<string> EmailDomain(string email) =>
        Option.From(email.Split('@').ElementAtOrDefault(1))
            .Filter(domain => domain.Contains('.'));

    public static Option<int> ParseQuantity(string? text) => Option.TryParse<int>(text);

    public static string Greeting(Option<User> user) => user.Match(
        some: found => $"Hello, {found.Name}",
        none: () => "Hello, guest");

    public static string Label(Option<User> user) => user switch
    {
        Some<User>(var found) => found.Name,
        None<User> => "unknown",
    };
}
```

Use `FirstOrNone`, `SingleOrNone`, `LastOrNone`, `TryGetValueAsOption` and `ToOption` instead of `FirstOrDefault`/`TryGetValue`/`?.` plus null checks. Public APIs return `Option<T>`, never `T?` for "might be missing".

## Result

```csharp
public sealed record OutOfStock : Error
{
    public required string Sku { get; init; }
}
```

```csharp
    public static Result<int, Error> Reserve(int available, string sku, int quantity) =>
        quantity <= available
            ? available - quantity
            : new OutOfStock { Message = $"Only {available} of {sku} left", Sku = sku };
```

```csharp
    public static int StatusCode(Result<User, Error> result) => result switch
    {
        Success<User, Error> => 200,
        Failure<User, Error>(NotFoundError) => 404,
        Failure<User, Error>(ValidationError) => 422,
        Failure<User, Error>(var error) => error is OutOfStock ? 409 : 500,
    };
```

```csharp
    public static Result<decimal, Error> TotalFor(IEnumerable<User> users, UserId id, string sku, int quantity, int available) =>
        from user in Find(users, id)
        from remaining in Reserve(available, sku, quantity)
        select remaining * 9.99m;
```

- Return a `Failure` for expected outcomes (not found, invalid input, conflict, upstream failure). Throw only for programmer errors and unrecoverable states.
- Wrap a throwing third-party call once at the edge: `ResultExtensions.ToResult(() => ...)` and `ToResultAsync` (static methods, not extension methods) turn any exception into an `InternalError` carrying `ExceptionType`.
- Built-in errors: `ValidationError`, `NotFoundError`, `UnauthorizedError`, `ForbiddenError`, `ConflictError`, `ExternalServiceError`, `BadRequestError`, `InternalError`, `TimeoutError`, `BulkheadRejectedError`, `RateLimitError`. Every error has `Message` (required), `Code`, `Metadata`.
- Derive domain errors from `Error` (it stays open). Add context as `required`/`init` members.
- `IFailable<TSelf, TError>` is implemented by `Result<T, TError>` only: `TSelf.Fail(error)` builds a failed result and `TryGetError(out error)` reads the error without throwing. It exists so generic code (Mediator behaviors) can handle every `Result<T, Error>` without knowing `T`, through a `TResponse : IFailable<TResponse, Error>` constraint. A custom behavior is in `mediator.md`; application code rarely needs it.

## Validation

```csharp
    public static Validation<Registration, ValidationError> Validate(RegistrationForm form) =>
        ValidName(form.Name).ZipWith(
            ValidEmail(form.Email),
            ValidAge(form.Age),
            (name, email, age) => new Registration(name, email, age));

    public static Result<Registration, ValidationError> Register(
        RegistrationForm form,
        Func<Registration, Result<Registration, ValidationError>> save) =>
        Validate(form).ToResult().Bind(save);
```

Validate with `Validation`, then switch to `Result` with `ToResult()` (it keeps the first error) for the sequential steps that follow. Stay in `Validation` when the caller needs every error.

## Either and conversions

```csharp
    public static Either<string, int> ParseOrKeep(string text) =>
        int.TryParse(text, out var number)
            ? Either.Right<string, int>(number)
            : Either.Left<string, int>(text);
```

Conversions: `option.ToResult(error)` (or a factory), `option.ToEither(left)`, `result.AsOption()`, `result.ToEither()`, `either.ToResult()`, `either.RightToOption()`, `either.LeftToOption()`, `validation.ToResult()`, `result.ToValidation()`. Either helpers: `GetLeftOrDefault`, `GetRightOrDefault`, `Flatten`, `FlattenLeft`, `Merge`, `Partition`.

## Gotchas

- Subclassing `Option`, `Result`, `Validation` or `Either` outside the library fails with CS9382. Extra failure kinds derive from `Error`; extra non-failure states go into your own `union`.
- `GetValueOrThrow` throws `InvalidOperationException` on a failed case. Use `Match` or `GetValueOrDefault` unless a failure is truly impossible.
- `Error.Metadata` (`IReadOnlyDictionary<string, object>?`) and `ValidationError.Errors` (`IReadOnlyDictionary<string, string[]>?`) are read-only, and each error keeps its own copy. Assign any dictionary (a `Dictionary` initializer, `ToDictionary`, `ToFrozenDictionary`) when you create the error; changing the source afterwards does not change the error. Each read of a field's messages returns a new array. Metadata values are not cloned, so store values that do not change. Two errors created from the same dictionary are not `==`, but `with` copies share it. `UnrecognizedError.AdditionalProperties` (`IReadOnlyDictionary<string, JsonElement>?`) is read-only in the same way, and its values are cloned.
- A `null` Option/Result/Validation passed to a collection operation throws `ArgumentException`; a `null` returned from a retried/memoized function throws `InvalidOperationException`.

API index: `Option`, `Some`, `None`, `Result`, `Success`, `Failure`, `Validation`, `Valid`, `Invalid`, `Either`, `Left`, `Right`, `Unit`, `Error`, `IFailable`, `ValidationError`, `NotFoundError`, `UnauthorizedError`, `ForbiddenError`, `ConflictError`, `ExternalServiceError`, `BadRequestError`, `InternalError`, `TimeoutError`, `BulkheadRejectedError`, `OptionExtensions`, `ResultExtensions`, `ValidationExtensions`, `EitherExtensions`, `TypeConversionExtensions`, `Try`, `TryAsync`, `TryParse`, `From`, `ToOption`, `FirstOrNone`, `SingleOrNone`, `LastOrNone`, `TryGetValueAsOption`, `Flatten`, `FlattenLeft`, `Merge`, `GetLeftOrDefault`, `GetRightOrDefault`, `ToResult`, `ToResultAsync`, `ToValidation`, `ToEither`, `AsOption`, `RightToOption`, `LeftToOption`, `GetValueOrDefault`, `GetValueOrThrow`, `OrElse`, `Match`, `MatchAsync`, `Tap`, `TapError`, `TapNone`, `TapInvalid`, `MapError`.
