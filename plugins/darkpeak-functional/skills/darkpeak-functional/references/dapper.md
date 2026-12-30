# Dapper extensions

Use when running SQL through Dapper and you want `Result<T, Error>` instead of try/catch around queries, nullable single-row results, or manual transaction commit/rollback. Extension methods on `DbConnection` (not `IDbConnection`).

Add: `dotnet add package DarkPeak.Functional.Dapper`

Every query/execute method takes `(sql, object? param = null, DbTransaction? transaction = null, int? commandTimeout = null, CommandType? commandType = null)`. None of them accepts a `CancellationToken`.

| Need | API | Notes |
|---|---|---|
| Many rows | `QueryResultAsync<T>` | `Result<IEnumerable<T>, Error>` |
| Exactly one row | `QuerySingleResultAsync<T>` | Zero or 2+ rows: `DatabaseError` with code `INVALID_RESULT_SET` |
| Zero or one row | `QuerySingleOrDefaultResultAsync<T>` | `Result<Option<T>, Error>`; 2+ rows: `INVALID_RESULT_SET` |
| First row | `QueryFirstResultAsync<T>` | Empty: `DatabaseError` with code `EMPTY_RESULT_SET` |
| First row or none | `QueryFirstOrDefaultResultAsync<T>` | `Result<Option<T>, Error>` |
| INSERT/UPDATE/DELETE | `ExecuteResultAsync` | `Result<int, Error>` = rows affected |
| Single value | `ExecuteScalarResultAsync<T>` | `Result<T, Error>`; a NULL scalar gives `Success` holding `default(T)` |
| Transaction | `ExecuteInTransactionAsync(operation, isolationLevel)` | Delegate is `(DbConnection, DbTransaction) => Task<Result<T, Error>>`; default `IsolationLevel.ReadCommitted`; Unit overload takes `Task<Result<Unit, Error>>` |
| Missing row as 404 | `*OrDefault*` then `.Bind(opt => opt.ToResult<T, Error>(new NotFoundError { ... }))` | `ToResult` is in `DarkPeak.Functional.Extensions` |

Failures are `DatabaseError : Error` with `Code`, `SqlState` (`string?`) and `ErrorNumber` (`int?`). A `DbException` keeps its `SqlState`/`ErrorNumber` under code `DATABASE`; a `TimeoutException` becomes code `TIMEOUT`; any other exception becomes code `DATABASE`.

```csharp
// The OrDefault variants return Option; a missing row is not a NotFoundError until you map it.
public Task<Result<Customer, Error>> GetAsync(int id) =>
    connection
        .QuerySingleOrDefaultResultAsync<Customer>("SELECT id, name, email FROM customers WHERE id = @id", new { id })
        .Bind(customer => customer.ToResult<Customer, Error>(NotFound(id)));

public Task<Result<Option<Customer>, Error>> FindByEmailAsync(string email) =>
    connection.QueryFirstOrDefaultResultAsync<Customer>(
        "SELECT id, name, email FROM customers WHERE email = @email",
        new { email });
```

```csharp
// The transaction commits on Success and rolls back on Failure or an exception.
public Task<Result<int, Error>> RegisterAsync(NewCustomer customer) =>
    connection.ExecuteInTransactionAsync((conn, transaction) =>
        conn
            .ExecuteScalarResultAsync<int>(
                "INSERT INTO customers (name, email) VALUES (@Name, @Email) RETURNING id",
                customer,
                transaction: transaction)
            .BindAsync(id => conn
                .ExecuteResultAsync(
                    "INSERT INTO audit (customer_id, action) VALUES (@id, 'registered')",
                    new { id },
                    transaction: transaction)
                .Map(_ => id)));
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
- `ExecuteInTransactionAsync` opens the connection if it is closed and leaves it open; the caller keeps ownership. A failure while opening or beginning the transaction throws instead of returning `Failure`. An exception thrown by the delegate rolls back and becomes a `DatabaseError`.
- There is no `CancellationToken` on any method in this package.
- The `Error` switch needs the final `Error other =>` arm because `Error` is open; do not use `_`.

API index: `DatabaseError`, `DbConnectionExtensions`, `DbConnectionTransactionExtensions`, `QueryResultAsync`, `QuerySingleResultAsync`, `QuerySingleOrDefaultResultAsync`, `QueryFirstResultAsync`, `QueryFirstOrDefaultResultAsync`, `ExecuteResultAsync`, `ExecuteScalarResultAsync`, `ExecuteInTransactionAsync`
