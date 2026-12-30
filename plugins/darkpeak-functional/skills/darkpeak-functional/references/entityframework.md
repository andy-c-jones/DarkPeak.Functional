# Entity Framework Core extensions

Use when querying or saving through an EF Core `DbContext` and you want `Result<T, Error>` and `Option<T>` instead of exceptions and nulls. Always project or map EF entities to immutable records at the data-layer boundary (see `examples/Boundaries.cs`).

Add: `dotnet add package DarkPeak.Functional.EntityFramework`

| Need | API | Notes |
|---|---|---|
| Save | `SaveChangesResultAsync(ct)` | `Result<int, Error>` = rows written. `DbUpdateConcurrencyException` becomes `ConcurrencyError`, `DbUpdateException` becomes `SaveChangesError` |
| Find by key | `FindResultAsync<T>(keys)` | `Result<Option<T>, Error>`, `T : class`. With a token: `FindResultAsync<T>([id], ct)` |
| First or none | `FirstOrDefaultResultAsync()` | On `IQueryable<T>` (`T : class`), `Result<Option<T>, Error>` |
| Single or none | `SingleOrDefaultResultAsync()` | Several rows: `EntityFrameworkError` with code `MULTIPLE_RESULTS` |
| First, must exist | `FirstResultAsync()` | Empty: `EntityFrameworkError` with code `EMPTY_RESULT_SET` |
| Single, must exist | `SingleResultAsync()` | Empty or several rows: code `INVALID_RESULT_SET` |
| List | `ToListResultAsync()` | `Result<List<T>, Error>` |
| Count / exists | `CountResultAsync()` / `AnyResultAsync()` | `Result<int, Error>` / `Result<bool, Error>` |
| Transaction | `ExecuteInTransactionAsync(ctx => ..., ct)` | Delegate gets the `DbContext` and returns `Task<Result<T, Error>>`; Unit overload takes `Task<Result<Unit, Error>>` |
| Missing row as 404 | `*OrDefault*` or `FindResultAsync`, then `.Bind(opt => opt.ToResult<T, Error>(new NotFoundError { ... }))` | `ToResult` is in `DarkPeak.Functional.Extensions` |

Pass the caller's token to queries, saves and transactions. An `OperationCanceledException` thrown while that token is cancelled propagates: do not look for cancellation in an `Error` switch. Without caller cancellation, `OperationCanceledException` and `TimeoutException` become `TimeoutError` (code `TIMEOUT`). Other unclassified exceptions become `EntityFrameworkError` (code `UNKNOWN`). `ConcurrencyError.ConflictingEntries` and `SaveChangesError.AffectedEntries` are lists of entity type names; `SaveChangesError.SqlState` is `string?`.

```csharp
// Filter and order on the entity, and project into the record last. A Where or OrderBy written against the
// constructor projection does not translate and fails at run time ("could not be translated").
private static readonly Expression<Func<ProductEntity, Product>> ToProduct = p => new Product(p.Id, p.Name, p.Price);

private IQueryable<ProductEntity> Entities => db.Products.AsNoTracking();

public Task<Result<List<Product>, Error>> ListAsync(CancellationToken cancellationToken) =>
    Entities.OrderBy(p => p.Name).Select(ToProduct).ToListResultAsync(cancellationToken);

public Task<Result<Product, Error>> GetAsync(int id, CancellationToken cancellationToken) =>
    Entities
        .Where(p => p.Id == id)
        .Select(ToProduct)
        .FirstOrDefaultResultAsync(cancellationToken)
        .Bind(product => product.ToResult<Product, Error>(
            new NotFoundError { Message = $"Product {id} was not found", ResourceType = "Product", ResourceId = id.ToString() }));
```

```csharp
public Task<Result<Product, Error>> AddAsync(NewProduct product, CancellationToken cancellationToken)
{
    var entity = new ProductEntity { Name = product.Name, Price = product.Price };
    db.Products.Add(entity);
    return db.SaveChangesResultAsync(cancellationToken)
        .Map(_ => new Product(entity.Id, entity.Name, entity.Price));
}

// The delegate must save itself; the transaction commits on Success and rolls back on Failure or an exception.
public Task<Result<int, Error>> AddAllAsync(IEnumerable<NewProduct> products, CancellationToken cancellationToken) =>
    db.ExecuteInTransactionAsync(
        context =>
        {
            context.Set<ProductEntity>().AddRange(products.Select(p => new ProductEntity { Name = p.Name, Price = p.Price }));
            return context.SaveChangesResultAsync(cancellationToken);
        },
        cancellationToken);
```

Caller cancellation is never an `Error`: it propagates as `OperationCanceledException`. A database timeout is the core `TimeoutError`, which does not derive from `EntityFrameworkError`, so match it on its own:

```csharp
public static string Describe(Error error) => error switch
{
    NotFoundError notFound => notFound.Message,
    ConcurrencyError concurrency => $"Changed by someone else: {string.Join(", ", concurrency.ConflictingEntries)}",
    SaveChangesError { SqlState: "23505" } => "That value already exists",
    TimeoutError => "The database did not respond in time",
    Error other => other.Message,
};
```

## Do not hand-roll

- `try { await db.SaveChangesAsync() } catch (DbUpdateConcurrencyException)`; use `SaveChangesResultAsync` and switch on `ConcurrencyError` / `SaveChangesError`.
- `await db.Set<T>().FindAsync(...)` returning null, or `FirstOrDefaultAsync` followed by a null check; use the `Result<Option<T>, Error>` methods.
- `BeginTransactionAsync` / `CommitAsync` / `RollbackAsync` with try/catch; use `ExecuteInTransactionAsync`.
- Returning entities from a repository; map to a record (project in the query, or map the entity right after loading).

## Gotchas

- Compose the query on the entity and put `.Select(record)` last. `Where` or `OrderBy` after a `Select(p => new Product(p.Id, ...))` fails at run time on SQLite (verified) with `EntityFrameworkError` code `UNKNOWN` and "The LINQ expression ... could not be translated", because EF cannot map `.Name` back through the constructor call. The failure comes back as a `Failure`, so a test that only checks for `Failure` would miss it.
- The delegate in `ExecuteInTransactionAsync` receives a plain `DbContext`: use `context.Set<TEntity>()`, not your typed `DbSet` properties. It must call `SaveChangesResultAsync` itself; nothing is saved automatically.
- `ExecuteInTransactionAsync` maps failures to begin the transaction without running the delegate. Once started, a returned `Failure` rolls back unchanged. Caller cancellation rolls back before throwing, including when the delegate succeeds with a cancelled token. A rollback or disposal error during cancellation is the cancellation exception's `InnerException`. The token is checked before commit, never passed to commit or rollback.
- `FindResultAsync<T>([id], ct)` needs the array form to select the cancellation-token overload; `FindResultAsync<T>(id)` uses the `params` overload with no token.
- `AddAsync` above reads `entity.Id` after the save, then maps to a record; the mutable entity never leaves the store.
- An `Error` switch needs a final `Error other =>` arm because `Error` is open; do not use `_`. `ConcurrencyError` and `SaveChangesError` derive from `EntityFrameworkError`; `TimeoutError` does not.

API index: `EntityFrameworkError`, `ConcurrencyError`, `SaveChangesError`, `DbContextExtensions`, `DbContextTransactionExtensions`, `SaveChangesResultAsync`, `FindResultAsync`, `FirstOrDefaultResultAsync`, `SingleOrDefaultResultAsync`, `FirstResultAsync`, `SingleResultAsync`, `ToListResultAsync`, `CountResultAsync`, `AnyResultAsync`, `ExecuteInTransactionAsync`
