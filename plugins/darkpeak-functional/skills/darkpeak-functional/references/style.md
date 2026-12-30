# Functional C# style

Use when: you write or change any C#. Apply the rules to the code you write or modify; leave untouched code alone unless asked to refactor it. Everything shown here compiles against the real packages (`examples/Style.cs`, `examples/CoreTypes.cs`).

## 1. Immutable data

- Model data as records. Use `required` + `init` members for records with several fields and positional records for small values. Never add a public setter.
- Change values with `with`. Never mutate a parameter, a field, or an element.
- Expose `IReadOnlyList<T>`/`IReadOnlyDictionary<K,V>`/`ImmutableArray<T>`/`FrozenDictionary<K,V>`; build them with collection expressions and LINQ, not by mutating a `List<T>` in a loop.
- Use `readonly record struct` only for small, hot value types.

```csharp
public sealed record Address(string Street, string City, string Postcode);

public sealed record Customer
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public required Address Address { get; init; }
    public ImmutableArray<string> Tags { get; init; } = [];
}

public static class CustomerOperations
{
    public static Customer Relocate(Customer customer, Address address) =>
        customer with { Address = address };

    public static Customer Tag(Customer customer, string tag) =>
        customer with { Tags = customer.Tags.Add(tag) };

    public static ImmutableArray<string> CitiesServed(IEnumerable<Customer> customers) =>
        [.. customers.Select(c => c.Address.City).Distinct().Order()];

    public static FrozenDictionary<string, int> CustomersPerCity(IEnumerable<Customer> customers) =>
        customers.CountBy(c => c.Address.City).ToFrozenDictionary();
}
```

## 2. Closed hierarchies and unions, not enums, flags or class hierarchies

- Alternatives that share a base: a `closed record` base with sealed record cases. Switch over it with no `_` arm; the compiler reports CS8509 when a case is missing, so treat CS8509 as an error.
- Alternatives that are unrelated types: a C# 15 `union`. Give each case its own record (never `union X(string, string)`). Add a `null` arm that throws, because `default(X)` holds no value.
- Never use an enum plus `switch` for behaviour that differs per case, a class hierarchy with virtual methods for plain data, or a `OneOf` type (removed in 2.0).

```csharp
public closed record PaymentMethod;

public sealed record Card(string Last4) : PaymentMethod;

public sealed record BankTransfer(string Iban) : PaymentMethod;

public sealed record Cash : PaymentMethod;

public static class Fees
{
    public static decimal For(PaymentMethod method, decimal amount) => method switch
    {
        Card => amount * 0.02m,
        BankTransfer => 0.50m,
        Cash => 0m,
    };
}
```

```csharp
public sealed record Email(string Address);

public sealed record Phone(string Number);

public union ContactPoint(Email, Phone);

public static class Contacts
{
    public static string Describe(ContactPoint contact) => contact switch
    {
        Email email => $"Email {email.Address}",
        Phone phone => $"Call {phone.Number}",
        null => throw new ArgumentException("The contact point was not initialized.", nameof(contact)),
    };
}
```

A `closed record` base can only be derived inside its own assembly. `Error` is deliberately open, so derive your own errors from `Error` (see `core-types.md`).

## 3. LINQ and expressions, not loops and statements

- Replace `foreach` that fills a list, sums, groups or filters with `Select`, `Where`, `Sum`, `Aggregate`, `GroupBy`, `CountBy`, `Zip`, `Order`.
- Prefer expression-bodied members, switch expressions, `is` patterns and `?:` over statement blocks.
- For collections of `Option`/`Result`/`Validation`, use `Choose`, `Sequence`, `Traverse` and `Join` (see `core-composition.md`), not a loop with a mutable list of errors.

```csharp
public static class InvoiceReports
{
    // LINQ instead of a loop that accumulates into a mutable local.
    public static decimal Outstanding(IEnumerable<Invoice> invoices, DateOnly today) =>
        invoices
            .Where(invoice => !invoice.Paid && invoice.Due < today)
            .Sum(invoice => invoice.Amount);

    public static ImmutableArray<string> OverdueNumbers(IEnumerable<Invoice> invoices, DateOnly today) =>
        [.. invoices
            .Where(invoice => !invoice.Paid && invoice.Due < today)
            .OrderBy(invoice => invoice.Due)
            .Select(invoice => invoice.Number)];

    public static decimal RunningBalance(IEnumerable<Invoice> invoices) =>
        invoices.Aggregate(0m, (balance, invoice) => invoice.Paid ? balance : balance + invoice.Amount);
}
```

## 4. Effects at the edges

Write a pure function that returns a decision, and perform the I/O in a thin shell that calls it. A loop is fine in the shell when each iteration is an effect.

```csharp
public static class Reminders
{
    public static ImmutableArray<Reminder> Decide(IEnumerable<Invoice> invoices, DateOnly today) =>
        [.. invoices
            .Where(invoice => !invoice.Paid && invoice.Due < today)
            .Select(invoice => new Reminder(invoice.Number, $"Invoice {invoice.Number} is overdue"))];

    public static async Task SendAllAsync(IEnumerable<Invoice> invoices, DateOnly today, Func<Reminder, Task> send)
    {
        foreach (var reminder in Decide(invoices, today))
        {
            await send(reminder);
        }
    }
}
```

## 5. Where mutation is acceptable

- Types a framework forces to be mutable: EF Core entities, `IOptions<T>` classes, serializer DTOs, `HttpContext`. Keep them at the edge and map to immutable domain records straight away. See `examples/Boundaries.cs` and `entityframework.md`.
- A measured hot path (benchmark first) and the internals of a performance-critical type. Keep the mutation private and expose an immutable API.
- Never let a mutable collection or `Dictionary` cross a public signature: expose `IReadOnlyList<T>` or `IReadOnlyDictionary<TKey, TValue>`, as `Error.Metadata` and `ValidationError.Errors` do, and copy what you are given (those two keep their own copy). Build the dictionary once when you create the error and never mutate it afterwards.

## 6. Feature status (checked by compiling on .NET SDK 11.0.101, default language version, no preview flag)

| Feature | Status |
|---|---|
| `closed record` (C# 15), `union` declarations (C# 15) | Compile with the default language version of `net11.0`. They need the .NET 11 SDK; older SDKs reject them |
| `required`, `init`, `with`, collection expressions and spreads, primary constructors | Stable |
| `CountBy`, `Order`, `ToFrozenDictionary` | Stable BCL (.NET 9 and later) |

If a project cannot use the .NET 11 SDK, do not emit `closed` or `union`: use a sealed-record hierarchy with a private-constructor base and keep the same switch-without-discard discipline.

## Do not write

```text
public List<string> Tags { get; set; }          // mutable property
var total = 0m; foreach (...) total += ...;     // accumulating loop
enum Kind { A, B }  + switch with default/_     // enum plus non-exhaustive switch
return null;  /  string? as a "missing" marker   // use Option<T>
throw new NotFoundException(...)                  // for an expected failure, return a Result
```
