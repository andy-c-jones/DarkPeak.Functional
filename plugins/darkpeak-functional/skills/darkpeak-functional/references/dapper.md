# Dapper extensions

Use when running SQL through Dapper and you want `Result<T, Error>` instead of try/catch around queries, nullable single-row results, or manual transaction commit/rollback. Extension methods on `DbConnection` (not `IDbConnection`).

Add: `dotnet add package DarkPeak.Functional.Dapper`

Every query/execute method takes `(sql, object? param = null, DbTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null, CancellationToken cancellationToken = default)`; pass the token by name (`cancellationToken: cancellationToken`).

| Need | API | Notes |
|---|---|---|
| Many rows | `QueryResultAsync<T>` | `Result<IEnumerable<T>, Error>` |
| Exactly one row | `QuerySingleResultAsync<T>` | Zero or 2+ rows: `DatabaseError` with code `INVALID_RESULT_SET` |
| Zero or one row | `QuerySingleOrDefaultResultAsync<T>` | `Result<Option<T>, Error>`; 2+ rows: `INVALID_RESULT_SET` |
| First row | `QueryFirstResultAsync<T>` | Empty: `DatabaseError` with code `EMPTY_RESULT_SET` |
| First row or none | `QueryFirstOrDefaultResultAsync<T>` | `Result<Option<T>, Error>` |
| INSERT/UPDATE/DELETE | `ExecuteResultAsync` | `Result<int, Error>` = rows affected |
| Single value | `ExecuteScalarResultAsync<T>` | `Result<T, Error>`; a NULL scalar gives `Success` holding `default(T)` |
| Transaction | `ExecuteInTransactionAsync(operation, isolationLevel, cancellationToken)` | Delegate is `(DbConnection, DbTransaction) => Task<Result<T, Error>>`; default `IsolationLevel.ReadCommitted`; Unit overload takes `Task<Result<Unit, Error>>` |
| Missing row as 404 | `*OrDefault*` then `.Bind(opt => opt.ToResult<T, Error>(new NotFoundError { ... }))` | `ToResult` is in `DarkPeak.Functional.Extensions` |

Failures are `DatabaseError : Error` with `Code`, `SqlState` (`string?`) and `ErrorNumber` (`int?`). A `DbException` keeps its `SqlState`/`ErrorNumber` under code `DATABASE`; a `TimeoutException` becomes code `TIMEOUT`; any other exception becomes code `DATABASE`. The one exception is the caller's cancellation: an `OperationCanceledException` thrown while the token is cancelled propagates instead of becoming a `DatabaseError`.

```csharp
// The OrDefault variants return Option; a missing row is not a NotFoundError until you map it.
public Task<Result<Customer, Error>> GetAsync(int id, CancellationToken cancellationToken) =>
    connection
        .QuerySingleOrDefaultResultAsync<Customer>(
            "SELECT id, name, email FROM customers WHERE id = @id",
            new { id },
            cancellationToken: cancellationToken)
        .Bind(customer => customer.ToResult<Customer, Error>(NotFound(id)));

public Task<Result<Option<Customer>, Error>> FindByEmailAsync(string email, CancellationToken cancellationToken) =>
    connection.QueryFirstOrDefaultResultAsync<Customer>(
        "SELECT id, name, email FROM customers WHERE email = @email",
        new { email },
        cancellationToken: cancellationToken);
```

```csharp
// The transaction commits on Success and rolls back on Failure, an exception or cancellation.
// Pass the token to the transaction and to every call inside it.
public Task<Result<int, Error>> RegisterAsync(NewCustomer customer, CancellationToken cancellationToken) =>
    connection.ExecuteInTransactionAsync(
        (conn, transaction) => conn
            .ExecuteScalarResultAsync<int>(
                "INSERT INTO customers (name, email) VALUES (@Name, @Email) RETURNING id",
                customer,
                transaction: transaction,
                cancellationToken: cancellationToken)
            .BindAsync(id => conn
                .ExecuteResultAsync(
                    "INSERT INTO audit (customer_id, action) VALUES (@id, 'registered')",
                    new { id },
                    transaction: transaction,
                    cancellationToken: cancellationToken)
                .Map(_ => id)),
        cancellationToken: cancellationToken);
```

```csharp
public static string Describe(Error error) => error switch
{
    NotFoundError notFound => notFound.Message,
    DatabaseError { Code: "TIMEOUT" } => "The database timed out",
    DatabaseError { SqlState: "23505" } => "That email is already registered",
    DatabaseError database => database.Message,
    Error other => other.Message,
};
```

## Do not hand-roll

- `try { await connection.QueryAsync<T>(...) } catch (DbException)`; use `QueryResultAsync<T>`.
- Mapping Dapper's `InvalidOperationException` for single/first, or returning `null` from `QuerySingleOrDefaultAsync`; use the `*OrDefault*` methods that return `Option<T>`.
- `BeginTransaction` / `Commit` / `Rollback` with try/catch; use `ExecuteInTransactionAsync`.
- Checking `rows == 0` with `if`/`throw`; Bind on `ExecuteResultAsync` and return a `NotFoundError` failure.

## Gotchas

- Not-found from `QuerySingleResultAsync`/`QueryFirstResultAsync` is a `DatabaseError`, never a `NotFoundError`. Use the `OrDefault` variant when the caller needs 404 semantics.
- Inside `ExecuteInTransactionAsync` you must pass `transaction: transaction` to each call; nothing is attached automatically.
- `ExecuteInTransactionAsync` opens the connection if it is closed and leaves it open; the caller keeps ownership. A failure while opening or beginning the transaction returns `Failure(DatabaseError)` without invoking the delegate or rolling back. An exception thrown by the delegate rolls back and becomes a `DatabaseError`, except for caller cancellation.
- Caller cancellation throws `OperationCanceledException`; it is never a `DatabaseError`, so do not handle it in an `Error` switch. In `ExecuteInTransactionAsync` it rolls back first, including when the token is cancelled by the time the delegate succeeds. A rollback or disposal error during cancellation is the cancellation exception's `InnerException`. The token is not passed into the delegate: capture it and pass it to each call inside.
- Dapper matches a positional record's constructor by exact column types. A provider that returns a wider type than the record declares fails with `DatabaseError`: "A parameterless default constructor or one matching signature (System.Int64 id, ...) is required". Verified with Microsoft.Data.Sqlite, which returns every INTEGER column as `Int64`, so a record with `int Id` cannot be read there; use `long` for such columns or a provider that returns `int` for int columns (PostgreSQL and SQL Server do). The wrapper itself (not-found mapping, transactions, rollback) was verified on SQLite.
- `SqlState` is only filled when the provider supplies it. Microsoft.Data.Sqlite reports a UNIQUE violation as `DatabaseError` with code `DATABASE`, an empty `SqlState` and `ErrorNumber` -2147467259, so the `SqlState: "23505"` arm in the example is PostgreSQL-specific; use the provider's own state or error number for other databases.
- The `Error` switch needs the final `Error other =>` arm because `Error` is open; do not use `_`.

API index: `DatabaseError`, `DbConnectionExtensions`, `DbConnectionTransactionExtensions`, `QueryResultAsync`, `QuerySingleResultAsync`, `QuerySingleOrDefaultResultAsync`, `QueryFirstResultAsync`, `QueryFirstOrDefaultResultAsync`, `ExecuteResultAsync`, `ExecuteScalarResultAsync`, `ExecuteInTransactionAsync`
