using DarkPeak.Functional;

namespace DarkPeak.Functional.Tests;

/// <summary>
/// Tests for Error type hierarchy.
/// </summary>
public class ErrorShould
{
    [Test]
    public async Task Create_validation_error_with_field_errors()
    {
        var error = new ValidationError
        {
            Message = "Validation failed",
            Errors = new Dictionary<string, string[]>
            {
                ["Name"] = ["Name is required"],
                ["Age"] = ["Must be positive"]
            }
        };

        await Assert.That(error.Message).IsEqualTo("Validation failed");
        await Assert.That(error.Errors).IsNotNull();
        await Assert.That(error.Errors!.Keys).Count().IsEqualTo(2);
    }

    [Test]
    public async Task Not_let_consumers_mutate_the_metadata_or_field_errors_of_a_shared_error()
    {
        var errors = SnippetCompiler.Errors("""
            var error = new ValidationError
            {
                Message = "m",
                Errors = new Dictionary<string, string[]> { ["Name"] = ["required"] },
                Metadata = new Dictionary<string, object> { ["attempt"] = 1 },
            };
            error.Metadata!["attempt"] = 2;
            error.Errors!.Add("Email", ["invalid"]);
            """);

        await Assert.That(errors).IsEquivalentTo(["CS0200", "CS1061"]);
    }

    [Test]
    public async Task Accept_any_read_only_dictionary_for_metadata_and_field_errors()
    {
        var errors = SnippetCompiler.Errors("""
            var fields = new[] { ("Name", "required") };
            var a = new ValidationError
            {
                Message = "m",
                Errors = fields.ToDictionary(field => field.Item1, field => new[] { field.Item2 }),
                Metadata = new Dictionary<string, object> { ["attempt"] = 1 },
            };
            var b = new ValidationError
            {
                Message = "m",
                Errors = System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(a.Errors!),
                Metadata = System.Collections.Immutable.ImmutableDictionary<string, object>.Empty.Add("attempt", 1),
            };
            IReadOnlyDictionary<string, string[]>? fieldErrors = b.Errors;
            IReadOnlyDictionary<string, object>? metadata = b.Metadata;
            """);

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task Keep_its_own_copy_of_the_metadata_when_the_source_dictionary_changes()
    {
        var payload = new List<int> { 1 };
        var source = new Dictionary<string, object> { ["attempt"] = 1, ["payload"] = payload };
        var error = new NotFoundError { Message = "m", Metadata = source };

        source["attempt"] = 2;
        source["added"] = true;
        source.Remove("payload");

        await Assert.That(error.Metadata!.Count).IsEqualTo(2);
        await Assert.That(error.Metadata["attempt"]).IsEqualTo(1);
        await Assert.That(error.Metadata["payload"]).IsSameReferenceAs(payload);
    }

    [Test]
    public async Task Keep_its_own_copy_of_the_field_errors_and_messages_when_the_source_changes()
    {
        var messages = new[] { "required" };
        var source = new Dictionary<string, string[]> { ["Name"] = messages };
        var error = new ValidationError { Message = "m", Errors = source };

        messages[0] = "changed";
        source["Email"] = ["invalid"];

        await Assert.That(error.Errors!.Keys).IsEquivalentTo(["Name"]);
        await Assert.That(error.Errors["Name"]).IsEquivalentTo(["required"]);
    }

    [Test]
    public async Task Not_let_consumers_mutate_the_additional_properties_of_an_unrecognized_error()
    {
        var errors = SnippetCompiler.Errors("""
            var error = new UnrecognizedError
            {
                Message = "m",
                AdditionalProperties = new Dictionary<string, System.Text.Json.JsonElement>(),
            };
            error.AdditionalProperties!["amount"] = default;
            error.AdditionalProperties.Clear();
            Dictionary<string, System.Text.Json.JsonElement>? mutable = error.AdditionalProperties;
            """);

        await Assert.That(errors).IsEquivalentTo(["CS0200", "CS1061", "CS0266"]);
    }

    [Test]
    public async Task Keep_its_own_copy_of_the_additional_properties_when_the_source_changes()
    {
        var document = System.Text.Json.JsonDocument.Parse("""{"amount":12.5,"card":{"last4":"4242"}}""");
        var source = new Dictionary<string, System.Text.Json.JsonElement>(StringComparer.OrdinalIgnoreCase)
        {
            ["amount"] = document.RootElement.GetProperty("amount"),
            ["card"] = document.RootElement.GetProperty("card"),
        };
        var error = new UnrecognizedError { Message = "m", AdditionalProperties = source };

        source.Remove("amount");
        source["added"] = default;
        document.Dispose();
        TryWrite(error.AdditionalProperties, "amount", default(System.Text.Json.JsonElement));

        await Assert.That(error.AdditionalProperties!.Keys).IsEquivalentTo(["amount", "card"]);
        await Assert.That(error.AdditionalProperties["AMOUNT"].GetDecimal()).IsEqualTo(12.5m);
        await Assert.That(error.AdditionalProperties["card"].GetProperty("last4").GetString()).IsEqualTo("4242");
        await Assert.That((error with { Code = "c" }).AdditionalProperties).IsSameReferenceAs(error.AdditionalProperties);
    }

    [Test]
    public async Task Copy_the_additional_properties_given_to_a_with_expression()
    {
        var error = new UnrecognizedError { Message = "m" };
        ((System.Text.Json.Serialization.IJsonOnDeserializing)(object)error).OnDeserializing();
        var source = new Dictionary<string, System.Text.Json.JsonElement>();

        var derived = error with { AdditionalProperties = source };
        source["added"] = default;

        await Assert.That(derived.AdditionalProperties!.Count).IsEqualTo(0);
        await Assert.That(() => ((IDictionary<string, System.Text.Json.JsonElement>)derived.AdditionalProperties).Clear())
            .Throws<NotSupportedException>();
    }

    [Test]
    public async Task Not_change_when_a_reader_modifies_the_collections_it_was_given()
    {
        var error = new ValidationError
        {
            Message = "m",
            Errors = new Dictionary<string, string[]> { ["Name"] = ["required"] },
            Metadata = new Dictionary<string, object> { ["attempt"] = 1 },
        };

        TryWrite(error.Metadata, "attempt", (object)2);
        TryWrite(error.Errors, "Email", new[] { "invalid" });
        error.Errors!["Name"][0] = "changed by indexer";
        error.Errors.TryGetValue("Name", out var viaTryGetValue);
        viaTryGetValue![0] = "changed by TryGetValue";
        foreach (var (_, fieldMessages) in error.Errors)
            fieldMessages[0] = "changed by enumeration";
        foreach (var fieldMessages in error.Errors.Values)
            fieldMessages[0] = "changed by Values";

        await Assert.That(error.Metadata!["attempt"]).IsEqualTo(1);
        await Assert.That(error.Errors.Keys).IsEquivalentTo(["Name"]);
        await Assert.That(error.Errors["Name"]).IsEquivalentTo(["required"]);
    }

    private static void TryWrite<TValue>(IReadOnlyDictionary<string, TValue>? dictionary, string key, TValue value)
    {
        try
        {
            ((IDictionary<string, TValue>)dictionary!)[key] = value;
        }
        catch (Exception exception) when (exception is InvalidCastException or NotSupportedException)
        {
        }
    }

    [Test]
    public async Task Keep_the_key_comparer_of_a_source_dictionary_and_share_its_copy_with_derived_errors()
    {
        var error = new ValidationError
        {
            Message = "m",
            Errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase) { ["Name"] = ["required"] },
            Metadata = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["Attempt"] = 1 },
        };
        var derived = error with { Code = "VALIDATION" };

        await Assert.That(error.Errors!["name"]).IsEquivalentTo(["required"]);
        await Assert.That(error.Metadata!["attempt"]).IsEqualTo(1);
        await Assert.That(derived.Errors).IsSameReferenceAs(error.Errors);
        await Assert.That(derived.Metadata).IsSameReferenceAs(error.Metadata);
    }

    [Test]
    public async Task Create_not_found_error_with_resource_info()
    {
        var error = new NotFoundError
        {
            Message = "User not found",
            ResourceType = "User",
            ResourceId = "123"
        };

        await Assert.That(error.Message).IsEqualTo("User not found");
        await Assert.That(error.ResourceType).IsEqualTo("User");
        await Assert.That(error.ResourceId).IsEqualTo("123");
    }

    [Test]
    public async Task Create_unauthorized_error_with_reason()
    {
        var error = new UnauthorizedError
        {
            Message = "Not authenticated",
            Reason = "Token expired"
        };

        await Assert.That(error.Message).IsEqualTo("Not authenticated");
        await Assert.That(error.Reason).IsEqualTo("Token expired");
    }

    [Test]
    public async Task Create_forbidden_error_with_resource()
    {
        var error = new ForbiddenError
        {
            Message = "Access denied",
            Resource = "/admin/settings"
        };

        await Assert.That(error.Message).IsEqualTo("Access denied");
        await Assert.That(error.Resource).IsEqualTo("/admin/settings");
    }

    [Test]
    public async Task Create_conflict_error_with_conflicting_resource()
    {
        var error = new ConflictError
        {
            Message = "Duplicate entry",
            ConflictingResource = "user@example.com"
        };

        await Assert.That(error.Message).IsEqualTo("Duplicate entry");
        await Assert.That(error.ConflictingResource).IsEqualTo("user@example.com");
    }

    [Test]
    public async Task Create_external_service_error_with_details()
    {
        var error = new ExternalServiceError
        {
            Message = "Service unavailable",
            ServiceName = "PaymentGateway",
            InnerMessage = "Connection timeout"
        };

        await Assert.That(error.Message).IsEqualTo("Service unavailable");
        await Assert.That(error.ServiceName).IsEqualTo("PaymentGateway");
        await Assert.That(error.InnerMessage).IsEqualTo("Connection timeout");
    }

    [Test]
    public async Task Create_bad_request_error_with_parameter()
    {
        var error = new BadRequestError
        {
            Message = "Invalid input",
            Parameter = "email"
        };

        await Assert.That(error.Message).IsEqualTo("Invalid input");
        await Assert.That(error.Parameter).IsEqualTo("email");
    }

    [Test]
    public async Task Create_internal_error_with_exception_type()
    {
        var error = new InternalError
        {
            Message = "Something went wrong",
            ExceptionType = "NullReferenceException"
        };

        await Assert.That(error.Message).IsEqualTo("Something went wrong");
        await Assert.That(error.ExceptionType).IsEqualTo("NullReferenceException");
    }

    [Test]
    public async Task Support_optional_code_on_all_errors()
    {
        var error = new NotFoundError
        {
            Message = "Not found",
            Code = "ERR_404"
        };

        await Assert.That(error.Code).IsEqualTo("ERR_404");
    }

    [Test]
    public async Task Support_optional_metadata_on_all_errors()
    {
        var error = new InternalError
        {
            Message = "Error",
            Metadata = new Dictionary<string, object>
            {
                ["RequestId"] = "abc-123",
                ["Timestamp"] = 1234567890L
            }
        };

        await Assert.That(error.Metadata).IsNotNull();
        await Assert.That(error.Metadata!.Keys).Count().IsEqualTo(2);
    }
}
