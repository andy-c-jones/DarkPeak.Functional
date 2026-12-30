using DarkPeak.Functional.Messaging.Contracts;

namespace DarkPeak.Functional.Messaging.Dapper.Tests;

// Adapter entry point: implement IOutboxStoreHarness over PostgreSQL (Testcontainers.PostgreSql in CI), return it here and delete the Skip
// attribute. The whole store contract then runs against the Dapper store. See tests/Messaging.Contracts/README.md.
[InheritsTests]
[Skip("The Dapper outbox store is not implemented yet.")]
public sealed class DapperOutboxStoreShould : OutboxStoreContract
{
    protected override Task<IOutboxStoreHarness> CreateHarnessAsync() => throw new NotImplementedException();
}
