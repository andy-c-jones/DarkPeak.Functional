using DarkPeak.Functional.EntityFramework;
using DarkPeak.Functional.Messaging.Contracts;
using Microsoft.EntityFrameworkCore;

namespace DarkPeak.Functional.Messaging.EntityFramework.Tests;

[InheritsTests]
public abstract class RelationalStoreContract : OutboxStoreContract
{
    private protected abstract Task<StoreHarness> CreateStoreAsync();

    protected override async Task<IOutboxStoreHarness> CreateHarnessAsync() => await CreateStoreAsync();

    protected static OutboxEntry Entry(string id) => new()
    {
        Id = id,
        ContentType = "text/plain",
        Body = "order"u8.ToArray(),
        Destination = "orders",
        OrderingKey = "account",
    };

    [Test]
    public async Task Track_until_save_and_preserve_staging_order_within_one_save()
    {
        await using var harness = await CreateStoreAsync();
        await using var db = await harness.OpenAsync();
        var first = Entry("z") with { CreatedAt = DateTimeOffset.UnixEpoch.AddDays(2) };
        var second = Entry("a") with { CreatedAt = DateTimeOffset.UnixEpoch };
        await using var transaction = await db.Database.BeginTransactionAsync();
        (await db.AddToOutboxAsync(first)).GetValueOrThrow();
        (await db.AddToOutboxAsync(second)).GetValueOrThrow();

        await Assert.That(await db.Database.SqlQueryRaw<string>("SELECT id FROM darkpeak_outbox").AnyAsync()).IsFalse();
        await db.SaveChangesAsync();
        await transaction.CommitAsync();

        var claims = (await harness.Store.ClaimAsync(2, TimeSpan.FromMinutes(1), CancellationToken.None)).GetValueOrThrow();
        await Assert.That(claims.Single().Entry.Id).IsEqualTo("z");
        await Assert.That(claims.Single().Entry.CreatedAt).IsEqualTo(first.CreatedAt);
        var blocked = (await harness.Store.ClaimAsync(2, TimeSpan.FromMinutes(1), CancellationToken.None)).GetValueOrThrow();
        await Assert.That(blocked.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Roll_back_business_writes_inbox_and_outbox_on_a_failed_result()
    {
        await using var harness = await CreateStoreAsync();
        await using var db = await harness.OpenAsync();
        var result = await db.ExecuteInTransactionAsync(async context =>
        {
            context.Add(new Order(1));
            (await context.TryRecordInboxAsync("billing", "m")).GetValueOrThrow();
            (await context.AddToOutboxAsync(Entry("one"))).GetValueOrThrow();
            await context.SaveChangesAsync();
            return Result.Failure<Unit, Error>(new ConflictError { Message = "Abort" });
        });

        await Assert.That(result is Failure<Unit, Error>(ConflictError)).IsTrue();
        await Assert.That(await db.Set<Order>().AnyAsync()).IsFalse();
        await Assert.That(await harness.ExistsAsync("one")).IsFalse();
        await Assert.That(await harness.RecordInboxAsync("billing", "m")).IsTypeOf<FirstDelivery>();
    }

    [Test]
    public async Task Reject_writes_outside_an_application_transaction()
    {
        await using var harness = await CreateStoreAsync();
        await using var db = await harness.OpenAsync();
        var staged = await db.AddToOutboxAsync(Entry("one"));
        var recorded = await db.TryRecordInboxAsync("billing", "m");
        await Assert.That(staged is Failure<Unit, Error>(MessagingConfigurationError)).IsTrue();
        await Assert.That(recorded is Failure<InboxOutcome, Error>(MessagingConfigurationError)).IsTrue();
        await Assert.That(db.ChangeTracker.HasChanges()).IsFalse();
        await Assert.That(await harness.RecordInboxAsync("billing", "m")).IsTypeOf<FirstDelivery>();
    }

    [Test]
    public async Task Record_a_concurrent_inbox_delivery_only_once()
    {
        await using var harness = await CreateStoreAsync();
        var outcomes = await Task.WhenAll(Enumerable.Range(0, 5)
            .Select(_ => Task.Run(() => harness.RecordInboxAsync("billing", "m"))));
        await Assert.That(outcomes.OfType<FirstDelivery>().Count()).IsEqualTo(1);
        await Assert.That(outcomes.OfType<Duplicate>().Count()).IsEqualTo(4);
    }

    [Test]
    public async Task Persist_only_the_bounded_underlying_error_description_and_clear_the_lease()
    {
        await using var harness = await CreateStoreAsync();
        await harness.AddAsync(Entry("one"));
        await using var db = await harness.OpenAsync();
        var cause = new PublishError { Message = "offline", Metadata = new Dictionary<string, object> { ["secret"] = "private" } };
        var first = await ClaimOneAsync();
        (await harness.Store.RescheduleAsync("one", first.LeaseToken, TimeSpan.Zero, cause.AsTransient(), CancellationToken.None))
            .GetValueOrThrow();
        await Assert.That(await LastErrorAsync()).IsEqualTo("PublishError: offline");

        var next = await ClaimOneAsync();
        var longCause = cause with { Message = new string('x', 600) };
        (await harness.Store.ParkAsync("one", next.LeaseToken, longCause.AsPermanent(), CancellationToken.None)).GetValueOrThrow();
        await Assert.That(await LastErrorAsync()).IsEqualTo(("PublishError: " + longCause.Message)[..500]);

        async Task<OutboxClaim> ClaimOneAsync() =>
            (await harness.Store.ClaimAsync(1, TimeSpan.FromMinutes(1), CancellationToken.None)).GetValueOrThrow().Single();

        Task<string> LastErrorAsync() => db.Database.SqlQueryRaw<string>("""
            SELECT last_error AS "Value" FROM darkpeak_outbox WHERE lease_token IS NULL AND leased_until IS NULL
            """).SingleAsync();
    }
}
