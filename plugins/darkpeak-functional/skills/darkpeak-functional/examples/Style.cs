using System.Collections.Frozen;
using System.Collections.Immutable;

namespace Examples.Style;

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

// A closed record replaces an enum plus switch, or a class hierarchy with virtual methods.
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

// A union holds one of several unrelated types; give each case its own record.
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

public sealed record Invoice(string Number, decimal Amount, bool Paid, DateOnly Due);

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

// Functional core, imperative shell: decide with a pure function, then perform the effect at the edge.
public sealed record Reminder(string InvoiceNumber, string Message);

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
