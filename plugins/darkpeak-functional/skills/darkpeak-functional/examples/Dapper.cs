using System.Data.Common;
using DarkPeak.Functional;
using DarkPeak.Functional.Dapper;
using DarkPeak.Functional.Extensions;

namespace Examples.Dapper;

public sealed record Customer(int Id, string Name, string Email);

public sealed record NewCustomer(string Name, string Email);

public sealed class CustomerRepository(DbConnection connection)
{
    public Task<Result<IEnumerable<Customer>, Error>> ListAsync(CancellationToken cancellationToken) =>
        connection.QueryResultAsync<Customer>(
            "SELECT id, name, email FROM customers ORDER BY name",
            cancellationToken: cancellationToken);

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

    public Task<Result<bool, Error>> EmailTakenAsync(string email, CancellationToken cancellationToken) =>
        connection
            .ExecuteScalarResultAsync<int>(
                "SELECT COUNT(*) FROM customers WHERE email = @email",
                new { email },
                cancellationToken: cancellationToken)
            .Map(count => count > 0);

    public Task<Result<Unit, Error>> RenameAsync(int id, string name, CancellationToken cancellationToken) =>
        connection
            .ExecuteResultAsync(
                "UPDATE customers SET name = @name WHERE id = @id",
                new { id, name },
                cancellationToken: cancellationToken)
            .Bind(rows => rows == 0
                ? Result.Failure<Unit, Error>(NotFound(id))
                : Result.Success<Unit, Error>(Unit.Value));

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

    private static NotFoundError NotFound(int id) =>
        new() { Message = $"Customer {id} was not found", ResourceType = "Customer", ResourceId = id.ToString() };
}

public static class CustomerMessages
{
    public static string Describe(Error error) => error switch
    {
        NotFoundError notFound => notFound.Message,
        DatabaseError { Code: "TIMEOUT" } => "The database timed out",
        DatabaseError { SqlState: "23505" } => "That email is already registered",
        DatabaseError database => database.Message,
        Error other => other.Message,
    };
}
