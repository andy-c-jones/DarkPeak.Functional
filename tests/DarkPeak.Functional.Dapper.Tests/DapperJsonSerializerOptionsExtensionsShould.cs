using System.Text.Json;

namespace DarkPeak.Functional.Dapper.Tests;

/// <summary>
/// Tests for JSON registration of the Dapper error types.
/// </summary>
public class DapperJsonSerializerOptionsExtensionsShould
{
    [Test]
    public async Task Round_trip_database_errors_as_their_own_type()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web).AddDapperErrorTypes();
        var result = Result.Failure<int, Error>(new DatabaseError { Message = "duplicate key", SqlState = "23505", ErrorNumber = -2147467259 });

        var json = JsonSerializer.Serialize(result, options);

        await Assert.That(json).Contains("\"error\":{\"$type\":\"database\",\"sqlState\":\"23505\",");
        await Assert.That(JsonSerializer.Deserialize<Result<int, Error>>(json, options)).IsEqualTo(result);
    }
}
