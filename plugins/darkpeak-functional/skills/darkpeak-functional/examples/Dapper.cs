using System.Data.Common;
using DarkPeak.Functional;
using DarkPeak.Functional.Dapper;
using DarkPeak.Functional.Extensions;

namespace Examples.Dapper;

public sealed record Customer(int Id, string Name, string Email);

public sealed record NewCustomer(string Name, string Email);

public sealed class CustomerRepository(DbConnection connection)
{
    public Task<Result<IEnumerable<Customer>, Error>> ListAsync() =>
        connection.QueryResultAsync<Customer>("SELECT id, name, email FROM customers ORDER BY name");

    // The OrDefault variants return Option; a missing row is not a NotFoundError until you map it.
    public Task<Result<Customer, Error>> GetAsync(int id) =>
        connection
            .QuerySingleOrDefaultResultAsync<Customer>("SELECT id, name, email FROM customers WHERE id = @id", new { id })
            .Bind(customer => customer.ToResult<Customer, Error>(NotFound(id)));

    public Task<Result<Option<Customer>, Error>> FindByEmailAsync(string email) =>
        connection.QueryFirstOrDefaultResultAsync<Customer>(
            "SELECT id, name, email FROM customers WHERE email = @email",
            new { email });

    public Task<Result<bool, Error>> EmailTakenAsync(string email) =>
        connection
            .ExecuteScalarResultAsync<int>("SELECT COUNT(*) FROM customers WHERE email = @email", new { email })
            .Map(count => count > 0);

    public Task<Result<Unit, Error>> RenameAsync(int id, string name) =>
        connection
            .ExecuteResultAsync("UPDATE customers SET name = @name WHERE id = @id", new { id, name })
            .Bind(rows => rows == 0
                ? Result.Failure<Unit, Error>(NotFound(id))
                : Result.Success<Unit, Error>(Unit.Value));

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
