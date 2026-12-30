using System.Text.Json;
using System.Text.Json.Serialization;
using DarkPeak.Functional.Json;

namespace DarkPeak.Functional.Tests;

/// <summary>
/// Tests for the opt-in compact Option JSON form.
/// </summary>
public class CompactOptionJsonConverterShould
{
    private static readonly JsonSerializerOptions Web = JsonSerializerOptions.Web;

    [Test]
    public async Task Write_some_as_its_value_and_none_as_null()
    {
        var json = JsonSerializer.Serialize(new Person("Ada", Option.Some("Augusta"), Option.None<int>()), Web);

        await Assert.That(json).IsEqualTo("""{"name":"Ada","middleName":"Augusta","age":null}""");
    }

    [Test]
    public async Task Read_a_value_as_some_and_null_as_none()
    {
        var person = JsonSerializer.Deserialize<Person>("""{"name":"Ada","middleName":null,"age":36}""", Web);

        await Assert.That(person).IsEqualTo(new Person("Ada", Option.None<string>(), Option.Some(36)));
    }

    [Test]
    public async Task Read_some_null_back_as_none()
    {
        var json = JsonSerializer.Serialize(new Person("Ada", Option.Some<string>(null!), Option.None<int>()), Web);

        var person = JsonSerializer.Deserialize<Person>(json, Web);

        await Assert.That(person!.MiddleName).IsEqualTo(Option.None<string>());
    }

    [Test]
    public async Task Apply_to_every_option_when_the_factory_is_registered()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { Converters = { new CompactOptionJsonConverterFactory() } };

        await Assert.That(JsonSerializer.Serialize(Option.Some(1), options)).IsEqualTo("1");
        await Assert.That(JsonSerializer.Serialize(Option.None<int>(), options)).IsEqualTo("null");
        await Assert.That(JsonSerializer.Serialize<object>(Option.Some(1), options)).IsEqualTo("1");
        await Assert.That(JsonSerializer.Serialize(Result.Success<Option<string>, Error>(Option.None<string>()), options))
            .IsEqualTo("""{"$type":"success","value":null}""");
        await Assert.That(JsonSerializer.Deserialize<Option<int>>("null", options)).IsEqualTo(Option.None<int>());
        await Assert.That(JsonSerializer.Deserialize<Some<int>>("2", options)).IsEqualTo(new Some<int>(2));
        await Assert.That(() => JsonSerializer.Deserialize<Some<int>>("null", options)).Throws<JsonException>();
    }

    private sealed record Person(
        string Name,
        [property: JsonConverter(typeof(CompactOptionJsonConverter<string>))] Option<string> MiddleName,
        [property: JsonConverter(typeof(CompactOptionJsonConverter<int>))] Option<int> Age);
}
