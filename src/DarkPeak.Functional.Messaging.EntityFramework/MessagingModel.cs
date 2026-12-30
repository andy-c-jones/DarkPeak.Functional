using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;

namespace DarkPeak.Functional.Messaging.EntityFramework;

internal sealed class OutboxRow
{
    public long Sequence { get; init; }
    public required string Id { get; init; }
    public required string Destination { get; init; }
    public string? Type { get; init; }
    public required string ContentType { get; init; }
    public required byte[] Body { get; init; }
    public required string Headers { get; init; }
    public string? CorrelationId { get; init; }
    public string? OrderingKey { get; init; }
    public DateTime CreatedAt { get; init; }
    public int Attempts { get; init; }
    public DateTime DueAt { get; init; }
    public DateTime? LeasedUntil { get; set; }
    public Guid? LeaseToken { get; set; }
    public DateTime? DispatchedAt { get; init; }
    public DateTime? ParkedAt { get; init; }
    public string? LastError { get; init; }

    public static OutboxRow FromEntry(OutboxEntry entry) => new()
    {
        Id = entry.Id,
        Destination = entry.Destination,
        Type = entry.Type,
        ContentType = entry.ContentType,
        Body = entry.Body.ToArray(),
        Headers = JsonSerializer.Serialize(entry.Headers),
        CorrelationId = entry.CorrelationId,
        OrderingKey = entry.OrderingKey,
        CreatedAt = entry.CreatedAt.UtcDateTime,
    };

    public OutboxClaim Claim(DateTime now, TimeSpan lease)
    {
        var token = Guid.NewGuid();
        LeaseToken = token;
        LeasedUntil = now + lease;
        return new OutboxClaim(new OutboxEntry
        {
            Id = Id,
            Destination = Destination,
            Type = Type,
            ContentType = ContentType,
            Body = Body,
            Headers = JsonSerializer.Deserialize<Dictionary<string, string>>(Headers)
                ?? throw new JsonException("Missing outbox headers."),
            CorrelationId = CorrelationId,
            OrderingKey = OrderingKey,
            CreatedAt = DateTime.SpecifyKind(CreatedAt, DateTimeKind.Utc),
        }, Attempts, token);
    }
}

internal sealed class InboxRow
{
    public required string Consumer { get; init; }
    public required string MessageId { get; init; }
    public DateTime RecordedAt { get; init; }
}

internal static class MessagingModel
{
    internal static bool IsPostgres(DbContext context) =>
        context.Database.ProviderName == "Npgsql.EntityFrameworkCore.PostgreSQL";

    internal static MessagingConfigurationError? UnsupportedProvider(DbContext context) =>
        IsPostgres(context) || context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite"
            ? null
            : new MessagingConfigurationError { Message = "The EF messaging store requires PostgreSQL or SQLite." };

    internal static string Table<T>(DbContext context)
    {
        var entity = context.Model.FindEntityType(typeof(T))
            ?? throw new InvalidOperationException("Call AddMessagingOutbox in OnModelCreating.");
        var name = entity.GetTableName() ?? throw new InvalidOperationException("Missing messaging table.");
        return context.GetService<ISqlGenerationHelper>().DelimitIdentifier(name, entity.GetSchema());
    }
}
