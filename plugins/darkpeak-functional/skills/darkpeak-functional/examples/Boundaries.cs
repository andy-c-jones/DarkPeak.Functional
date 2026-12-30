using System.Collections.Immutable;
using DarkPeak.Functional;
using DarkPeak.Functional.EntityFramework;
using DarkPeak.Functional.Extensions;
using Microsoft.EntityFrameworkCore;

namespace Examples.Boundaries;

// Mutable and owned by EF Core: it stays inside the data layer.
public sealed class CustomerEntity
{
    public int Id { get; set; }

    public string Name { get; set; } = "";

    public string Email { get; set; } = "";

    public bool Active { get; set; }
}

public sealed class AccountContext(DbContextOptions<AccountContext> options) : DbContext(options)
{
    public DbSet<CustomerEntity> Customers => Set<CustomerEntity>();
}

// Immutable domain model: the only shape the rest of the application sees.
public sealed record Customer
{
    public required int Id { get; init; }

    public required string Name { get; init; }

    public required string Email { get; init; }

    public required bool Active { get; init; }
}

public static class CustomerMapping
{
    public static Customer ToDomain(CustomerEntity entity) =>
        new() { Id = entity.Id, Name = entity.Name, Email = entity.Email, Active = entity.Active };
}

public sealed class CustomerRepository(AccountContext db)
{
    public Task<Result<Customer, Error>> GetAsync(int id, CancellationToken cancellationToken) =>
        db.FindResultAsync<CustomerEntity>([id], cancellationToken)
            .Bind(found => found
                .Map(CustomerMapping.ToDomain)
                .ToResult<Customer, Error>(new NotFoundError { Message = $"Customer {id} was not found" }));

    public Task<Result<ImmutableArray<Customer>, Error>> ListActiveAsync(CancellationToken cancellationToken) =>
        db.Customers
            .AsNoTracking()
            .Where(customer => customer.Active)
            .OrderBy(customer => customer.Name)
            .ToListResultAsync(cancellationToken)
            .Map(entities => entities.Select(CustomerMapping.ToDomain).ToImmutableArray());
}

// Bound from configuration by the framework, so it needs setters. It is only read at startup.
public sealed class MailOptions
{
    public string Host { get; set; } = "";

    public int Port { get; set; } = 25;

    public string? Sender { get; set; }
}

public sealed record MailSettings(string Host, int Port, string Sender);

public static class MailSettingsMapping
{
    public static Result<MailSettings, Error> ToSettings(MailOptions options) =>
        from host in Require(options.Host, nameof(options.Host))
        from sender in Require(options.Sender, nameof(options.Sender))
        select new MailSettings(host, options.Port, sender);

    private static Result<string, Error> Require(string? value, string name) =>
        Option.From(value)
            .Filter(text => !string.IsNullOrWhiteSpace(text))
            .ToResult<string, Error>(new BadRequestError { Message = $"{name} is required", Parameter = name });
}
