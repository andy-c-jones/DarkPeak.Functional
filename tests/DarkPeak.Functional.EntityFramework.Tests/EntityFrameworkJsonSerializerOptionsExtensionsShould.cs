using System.Text.Json;

namespace DarkPeak.Functional.EntityFramework.Tests;

/// <summary>
/// Tests for JSON registration of the Entity Framework Core error types.
/// </summary>
public class EntityFrameworkJsonSerializerOptionsExtensionsShould
{
    private static readonly JsonSerializerOptions Options =
        new JsonSerializerOptions(JsonSerializerDefaults.Web).AddEntityFrameworkErrorTypes();

    [Test]
    public async Task Round_trip_entity_framework_errors_as_their_own_types()
    {
        var general = new EntityFrameworkError { Message = "cancelled", Code = "CANCELLED" };
        var save = new SaveChangesError { Message = "save failed", SqlState = "23503", AffectedEntries = ["Order"] };

        var generalJson = JsonSerializer.Serialize<Error>(general, Options);
        var saveJson = JsonSerializer.Serialize<Error>(save, Options);
        var readSave = (SaveChangesError)JsonSerializer.Deserialize<Error>(saveJson, Options)!;

        await Assert.That(generalJson).StartsWith("{\"$type\":\"entityFramework\",");
        await Assert.That(saveJson).StartsWith("{\"$type\":\"saveChanges\",");
        await Assert.That(JsonSerializer.Deserialize<Error>(generalJson, Options)).IsEqualTo(general);
        await Assert.That(readSave.SqlState).IsEqualTo("23503");
        await Assert.That(readSave.AffectedEntries).IsEquivalentTo(["Order"]);
    }

    [Test]
    public async Task Round_trip_subtypes_declared_as_entity_framework_error()
    {
        var result = Result.Failure<int, EntityFrameworkError>(new ConcurrencyError { Message = "conflict", ConflictingEntries = ["Order"] });

        var json = JsonSerializer.Serialize(result, Options);
        var read = JsonSerializer.Deserialize<Result<int, EntityFrameworkError>>(json, Options);

        await Assert.That(json).Contains("\"error\":{\"$type\":\"concurrency\",");
        await Assert.That(read).IsTypeOf<Failure<int, EntityFrameworkError>>();
        var error = ((Failure<int, EntityFrameworkError>)read!).Error;
        await Assert.That(error).IsTypeOf<ConcurrencyError>();
        await Assert.That(((ConcurrencyError)error).ConflictingEntries).IsEquivalentTo(["Order"]);
    }
}
