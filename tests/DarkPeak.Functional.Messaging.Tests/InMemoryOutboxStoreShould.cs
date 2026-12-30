using DarkPeak.Functional.Messaging.Contracts;
using DarkPeak.Functional.Messaging.InMemory;

namespace DarkPeak.Functional.Messaging.Tests;

// The reference run of the store contract; a database store must pass the same tests.
[InheritsTests]
public sealed class InMemoryOutboxStoreShould : OutboxStoreContract
{
    protected override Task<IOutboxStoreHarness> CreateHarnessAsync() => Task.FromResult<IOutboxStoreHarness>(new Harness());

    private sealed class Harness : IOutboxStoreHarness
    {
        private readonly InMemoryOutboxStore _store = new();

        public IOutboxStore Store => _store;

        public Task AddAsync(OutboxEntry entry)
        {
            _store.Add(entry);
            return Task.CompletedTask;
        }

        // There is no transaction in memory: nothing is written, which is what a rollback leaves behind.
        public Task AddInRolledBackTransactionAsync(OutboxEntry entry) => Task.CompletedTask;

        public Task<bool> ExistsAsync(string id) => Task.FromResult(_store.Contains(id));

        public Task<bool> IsParkedAsync(string id) => Task.FromResult(_store.Parked.Contains(id));

        public Task<InboxOutcome> RecordInboxAsync(string consumer, string messageId) =>
            Task.FromResult(_store.TryRecordInbox(consumer, messageId));

        public Task<InboxOutcome> RecordInboxInRolledBackTransactionAsync(string consumer, string messageId) =>
            Task.FromResult<InboxOutcome>(new FirstDelivery());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
