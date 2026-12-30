using System.Text;

namespace DarkPeak.Functional.Messaging.Contracts;

/// <summary>
/// What an outbox and inbox store needs from a concrete database for the contract suite: adding an entry the way the store's own
/// <c>AddToOutbox</c> method does (inside a transaction), and the few things the SPI does not expose. A store package's test project links
/// this folder, implements this interface and derives from <see cref="OutboxStoreContract"/>.
/// </summary>
public interface IOutboxStoreHarness : IAsyncDisposable
{
    /// <summary>Gets the store under test.</summary>
    IOutboxStore Store { get; }

    /// <summary>Adds an entry in a transaction that commits.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>A task that completes once the entry is committed.</returns>
    Task AddAsync(OutboxEntry entry);

    /// <summary>Adds an entry in a transaction that is then rolled back.</summary>
    /// <param name="entry">The entry.</param>
    /// <returns>A task that completes once the transaction was rolled back.</returns>
    Task AddInRolledBackTransactionAsync(OutboxEntry entry);

    /// <summary>Says whether the store still holds an entry, sent or not.</summary>
    /// <param name="id">The entry id.</param>
    /// <returns><c>true</c> when the entry exists.</returns>
    Task<bool> ExistsAsync(string id);

    /// <summary>Says whether an entry was given up on.</summary>
    /// <param name="id">The entry id.</param>
    /// <returns><c>true</c> when the entry is parked.</returns>
    Task<bool> IsParkedAsync(string id);

    /// <summary>Records a message id in the inbox in a transaction that commits.</summary>
    /// <param name="consumer">The consumer's name.</param>
    /// <param name="messageId">The logical message id.</param>
    /// <returns>Whether it was the first delivery.</returns>
    Task<InboxOutcome> RecordInboxAsync(string consumer, string messageId);

    /// <summary>Records a message id in the inbox in a transaction that is then rolled back.</summary>
    /// <param name="consumer">The consumer's name.</param>
    /// <param name="messageId">The logical message id.</param>
    /// <returns>The outcome inside the transaction.</returns>
    Task<InboxOutcome> RecordInboxInRolledBackTransactionAsync(string consumer, string messageId);
}

/// <summary>
/// What every <see cref="IOutboxStore"/> must do, as tests: leases that exclude and expire, retries with a delay, parking, one entry per
/// ordering key at a time in staging order, atomicity with the caller's transaction, and inbox deduplication.
/// </summary>
public abstract class OutboxStoreContract
{
    private static readonly TimeSpan ShortLease = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan LongLease = TimeSpan.FromMinutes(5);

    /// <summary>Creates the harness for one test over an empty store. It is disposed when the test ends.</summary>
    /// <returns>The harness.</returns>
    protected abstract Task<IOutboxStoreHarness> CreateHarnessAsync();

    private static OutboxEntry Entry(string id, string? key = null) => new()
    {
        Id = id,
        Destination = "orders",
        Type = "contract.test",
        ContentType = "application/json",
        Body = Encoding.UTF8.GetBytes($$"""{"id":"{{id}}"}"""),
        Headers = new Dictionary<string, string> { [MessagingHeaders.TraceParent] = "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01" },
        CorrelationId = "corr",
        OrderingKey = key,
    };

    private static async Task<IReadOnlyList<OutboxClaim>> ClaimAsync(IOutboxStoreHarness harness, int max, TimeSpan? lease = null) =>
        ((Success<IReadOnlyList<OutboxClaim>, Error>)await harness.Store.ClaimAsync(max, lease ?? LongLease, CancellationToken.None)).Value;

    [Test]
    public async Task Claim_due_entries_oldest_first_up_to_the_maximum_with_everything_that_was_staged()
    {
        await using var harness = await CreateHarnessAsync();
        for (var i = 1; i <= 4; i++)
            await harness.AddAsync(Entry($"e-{i}"));

        var claimed = await ClaimAsync(harness, 3);

        await Assert.That(claimed.Select(claim => claim.Entry.Id)).IsEquivalentTo(["e-1", "e-2", "e-3"], TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var first = claimed[0];
        await Assert.That(first.Attempts).IsEqualTo(0);
        await Assert.That(first.Entry.Destination).IsEqualTo("orders");
        await Assert.That(first.Entry.Type).IsEqualTo("contract.test");
        await Assert.That(first.Entry.ContentType).IsEqualTo("application/json");
        await Assert.That(first.Entry.CorrelationId).IsEqualTo("corr");
        await Assert.That(Encoding.UTF8.GetString(first.Entry.Body.Span)).IsEqualTo("""{"id":"e-1"}""");
        await Assert.That(first.Entry.Headers[MessagingHeaders.TraceParent]).IsEqualTo("00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01");
    }

    [Test]
    public async Task Not_hand_out_a_claimed_entry_again_while_its_lease_lasts()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.AddAsync(Entry("e-1"));

        var first = await ClaimAsync(harness, 10);
        var second = await ClaimAsync(harness, 10);

        await Assert.That(first.Count).IsEqualTo(1);
        await Assert.That(second.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Hand_out_an_entry_again_once_its_lease_expired()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.AddAsync(Entry("e-1"));

        await ClaimAsync(harness, 10, ShortLease);
        await Task.Delay(ShortLease * 3);
        var again = await ClaimAsync(harness, 10);

        await Assert.That(again.Select(claim => claim.Entry.Id)).IsEquivalentTo(["e-1"]);
    }

    [Test]
    public async Task Never_claim_the_same_entry_for_two_dispatchers_at_once()
    {
        await using var harness = await CreateHarnessAsync();
        for (var i = 1; i <= 20; i++)
            await harness.AddAsync(Entry($"e-{i}"));

        var claims = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => ClaimAsync(harness, 5))));
        var ids = claims.SelectMany(claim => claim).Select(claim => claim.Entry.Id).ToList();

        await Assert.That(ids.Count).IsEqualTo(20);
        await Assert.That(ids.Distinct().Count()).IsEqualTo(20);
    }

    [Test]
    public async Task Take_a_completed_entry_out_of_circulation_and_purge_it_once_old_enough()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.AddAsync(Entry("e-1"));
        await ClaimAsync(harness, 10, ShortLease);

        await harness.Store.CompleteAsync("e-1", CancellationToken.None);
        await Task.Delay(ShortLease * 3);

        await Assert.That((await ClaimAsync(harness, 10)).Count).IsEqualTo(0);
        await Assert.That(await harness.ExistsAsync("e-1")).IsTrue();

        var purged = await harness.Store.PurgeAsync(TimeSpan.Zero, CancellationToken.None);

        await Assert.That(purged.GetValueOrDefault(0)).IsEqualTo(1);
        await Assert.That(await harness.ExistsAsync("e-1")).IsFalse();
    }

    [Test]
    public async Task Hold_a_rescheduled_entry_back_until_it_is_due_and_count_the_failed_attempt()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.AddAsync(Entry("e-1"));
        await ClaimAsync(harness, 10);

        await harness.Store.RescheduleAsync("e-1", ShortLease * 2, new ExternalServiceError { Message = "broker down" }, CancellationToken.None);

        await Assert.That((await ClaimAsync(harness, 10)).Count).IsEqualTo(0);
        await Task.Delay(ShortLease * 4);
        var due = await ClaimAsync(harness, 10);

        await Assert.That(due.Single().Entry.Id).IsEqualTo("e-1");
        await Assert.That(due.Single().Attempts).IsEqualTo(1);
    }

    [Test]
    public async Task Keep_a_parked_entry_for_inspection_and_never_claim_or_purge_it()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.AddAsync(Entry("e-1"));
        await ClaimAsync(harness, 10);

        await harness.Store.ParkAsync("e-1", new PublishError { Message = "no such exchange" }, CancellationToken.None);
        await harness.Store.PurgeAsync(TimeSpan.Zero, CancellationToken.None);

        await Assert.That((await ClaimAsync(harness, 10)).Count).IsEqualTo(0);
        await Assert.That(await harness.IsParkedAsync("e-1")).IsTrue();
        await Assert.That(await harness.ExistsAsync("e-1")).IsTrue();
    }

    [Test]
    public async Task Claim_entries_of_different_keys_together_but_one_entry_per_key_in_staging_order()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.AddAsync(Entry("a-1", "A"));
        await harness.AddAsync(Entry("a-2", "A"));
        await harness.AddAsync(Entry("b-1", "B"));
        await harness.AddAsync(Entry("n-1"));
        await harness.AddAsync(Entry("n-2"));

        var claimed = await ClaimAsync(harness, 10);

        await Assert.That(claimed.Select(claim => claim.Entry.Id)).IsEquivalentTo(["a-1", "b-1", "n-1", "n-2"]);

        await harness.Store.CompleteAsync("a-1", CancellationToken.None);
        var next = await ClaimAsync(harness, 10);

        await Assert.That(next.Select(claim => claim.Entry.Id)).IsEquivalentTo(["a-2"]);
    }

    [Test]
    public async Task Hold_back_later_entries_of_a_key_while_an_earlier_one_waits_for_its_retry()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.AddAsync(Entry("a-1", "A"));
        await harness.AddAsync(Entry("a-2", "A"));
        await ClaimAsync(harness, 10);

        await harness.Store.RescheduleAsync("a-1", ShortLease * 2, new ExternalServiceError { Message = "broker down" }, CancellationToken.None);

        await Assert.That((await ClaimAsync(harness, 10)).Count).IsEqualTo(0);
        await Task.Delay(ShortLease * 4);
        var due = await ClaimAsync(harness, 10);

        await Assert.That(due.Select(claim => claim.Entry.Id)).IsEquivalentTo(["a-1"]);
    }

    [Test]
    public async Task Let_later_entries_of_a_key_go_ahead_of_a_parked_one()
    {
        await using var harness = await CreateHarnessAsync();
        await harness.AddAsync(Entry("a-1", "A"));
        await harness.AddAsync(Entry("a-2", "A"));
        await ClaimAsync(harness, 1);

        await harness.Store.ParkAsync("a-1", new PublishError { Message = "no such exchange" }, CancellationToken.None);
        var next = await ClaimAsync(harness, 10);

        await Assert.That(next.Select(claim => claim.Entry.Id)).IsEquivalentTo(["a-2"]);
    }

    [Test]
    public async Task Never_see_an_entry_that_was_added_in_a_rolled_back_transaction()
    {
        await using var harness = await CreateHarnessAsync();

        await harness.AddInRolledBackTransactionAsync(Entry("gone"));

        await Assert.That((await ClaimAsync(harness, 10)).Count).IsEqualTo(0);
        await Assert.That(await harness.ExistsAsync("gone")).IsFalse();
    }

    [Test]
    public async Task Recognise_a_duplicate_message_per_consumer()
    {
        await using var harness = await CreateHarnessAsync();

        var first = await harness.RecordInboxAsync("billing", "m-1");
        var again = await harness.RecordInboxAsync("billing", "m-1");
        var other = await harness.RecordInboxAsync("shipping", "m-1");

        await Assert.That(first).IsTypeOf<FirstDelivery>();
        await Assert.That(again).IsTypeOf<Duplicate>();
        await Assert.That(other).IsTypeOf<FirstDelivery>();
    }

    [Test]
    public async Task Not_remember_a_message_id_recorded_in_a_rolled_back_transaction()
    {
        await using var harness = await CreateHarnessAsync();

        var inside = await harness.RecordInboxInRolledBackTransactionAsync("billing", "m-1");
        var afterwards = await harness.RecordInboxAsync("billing", "m-1");

        await Assert.That(inside).IsTypeOf<FirstDelivery>();
        await Assert.That(afterwards).IsTypeOf<FirstDelivery>();
    }
}
