using DarkPeak.Functional.Messaging.Contracts;

namespace DarkPeak.Functional.Messaging.EntityFramework.Tests;

// Adapter entry point: implement IOutboxStoreHarness over PostgreSQL (Testcontainers.PostgreSql in CI), return it here and delete the Skip
// attribute. The whole store contract then runs against the EF store. See tests/Messaging.Contracts/README.md.
[InheritsTests]
[Skip("The Entity Framework outbox store is not implemented yet.")]
public sealed class EntityFrameworkOutboxStoreShould : OutboxStoreContract
{
    protected override Task<IOutboxStoreHarness> CreateHarnessAsync() => throw new NotImplementedException();
}
