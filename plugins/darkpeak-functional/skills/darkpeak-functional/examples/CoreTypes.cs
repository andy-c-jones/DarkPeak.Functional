using DarkPeak.Functional;
using DarkPeak.Functional.Extensions;

namespace Examples.CoreTypes;

public sealed record UserId(Guid Value);

public sealed record User(UserId Id, string Name, string Email);

public sealed record OutOfStock : Error
{
    public required string Sku { get; init; }
}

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

public static class Failures
{
    public static Result<User, Error> Find(IEnumerable<User> users, UserId id) =>
        users
            .FirstOrNone(user => user.Id == id)
            .ToResult<User, Error>(() => new NotFoundError
            {
                Message = $"User {id.Value} was not found",
                ResourceType = nameof(User),
                ResourceId = id.Value.ToString(),
            });

    public static Result<int, Error> Reserve(int available, string sku, int quantity) =>
        quantity <= available
            ? available - quantity
            : new OutOfStock { Message = $"Only {available} of {sku} left", Sku = sku };

    // Wrap a throwing third-party call once, at the edge; an exception becomes an InternalError.
    public static Result<Uri, Error> ParseUri(string text) =>
        ResultExtensions.ToResult(() => new Uri(text));

    // Expected failures are values; the exhaustive switch maps each kind of error at the edge.
    public static int StatusCode(Result<User, Error> result) => result switch
    {
        Success<User, Error> => 200,
        Failure<User, Error>(NotFoundError) => 404,
        Failure<User, Error>(ValidationError) => 422,
        Failure<User, Error>(var error) => error is OutOfStock ? 409 : 500,
    };

    public static Result<string, Error> Welcome(IEnumerable<User> users, UserId id) =>
        Find(users, id)
            .Map(user => user.Name)
            .Tap(name => Console.WriteLine($"Found {name}"))
            .TapError(error => Console.WriteLine($"Lookup failed: {error.Message}"));

    // Query syntax composes dependent steps; the first failure short-circuits.
    public static Result<decimal, Error> TotalFor(IEnumerable<User> users, UserId id, string sku, int quantity, int available) =>
        from user in Find(users, id)
        from remaining in Reserve(available, sku, quantity)
        select remaining * 9.99m;
}

public sealed record RegistrationForm(string Name, string Email, int Age);

public sealed record Registration(string Name, string Email, int Age);

public static class Registrations
{
    static Validation<string, ValidationError> ValidName(string name) =>
        string.IsNullOrWhiteSpace(name)
            ? Validation.Invalid<string, ValidationError>(new ValidationError { Message = "Name is required" })
            : Validation.Valid<string, ValidationError>(name.Trim());

    static Validation<string, ValidationError> ValidEmail(string email) =>
        email.Contains('@')
            ? Validation.Valid<string, ValidationError>(email.Trim().ToLowerInvariant())
            : Validation.Invalid<string, ValidationError>(new ValidationError { Message = "A valid email is required" });

    static Validation<int, ValidationError> ValidAge(int age) =>
        age is >= 18 and <= 120
            ? Validation.Valid<int, ValidationError>(age)
            : Validation.Invalid<int, ValidationError>(new ValidationError { Message = "Age must be between 18 and 120" });

    // Validation accumulates every error; Result stops at the first.
    public static Validation<Registration, ValidationError> Validate(RegistrationForm form) =>
        ValidName(form.Name).ZipWith(
            ValidEmail(form.Email),
            ValidAge(form.Age),
            (name, email, age) => new Registration(name, email, age));

    public static Result<Registration, ValidationError> Register(
        RegistrationForm form,
        Func<Registration, Result<Registration, ValidationError>> save) =>
        Validate(form).ToResult().Bind(save);

    public static string Summary(Validation<Registration, ValidationError> validation) => validation switch
    {
        Valid<Registration, ValidationError>(var registration) => $"Welcome {registration.Name}",
        Invalid<Registration, ValidationError>(var errors) => string.Join("; ", errors.Select(error => error.Message)),
    };
}

public static class Branches
{
    // Either is for two legitimate outcomes, not success and failure.
    public static Either<string, int> ParseOrKeep(string text) =>
        int.TryParse(text, out var number)
            ? Either.Right<string, int>(number)
            : Either.Left<string, int>(text);

    public static string Describe(Either<string, int> value) => value switch
    {
        Left<string, int>(var text) => $"Text: {text}",
        Right<string, int>(var number) => $"Number: {number}",
    };
}
