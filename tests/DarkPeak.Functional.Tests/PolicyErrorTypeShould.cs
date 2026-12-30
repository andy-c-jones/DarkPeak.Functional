using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace DarkPeak.Functional.Tests;

/// <summary>
/// The policies that create their own errors (timeout, circuit breaker, bulkhead, rate limit and the
/// composite) only accept <c>Result&lt;T, Error&gt;</c>. These tests compile snippets against the library
/// to prove that a narrower error type is rejected by the compiler instead of failing at run time.
/// </summary>
public class PolicyErrorTypeShould
{
    private const string Usings = """
        global using System;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using DarkPeak.Functional;
        global using DarkPeak.Functional.Extensions;
        """;

    private static readonly Lazy<MetadataReference[]> References = new(() =>
        ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Select(path => (MetadataReference)MetadataReference.CreateFromFile(path))
            .ToArray());

    private static string[] Errors(string body)
    {
        var source = $$"""
            public static class Snippet
            {
                static NotFoundError Missing => new() { Message = "missing" };

                public static async Task Run()
                {
                    {{body}}
                }
            }
            """;

        var compilation = CSharpCompilation.Create(
            "Snippet",
            [CSharpSyntaxTree.ParseText(Usings), CSharpSyntaxTree.ParseText(source)],
            References.Value,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        return compilation.GetDiagnostics()
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(diagnostic => diagnostic.Id)
            .ToArray();
    }

    [Test]
    public async Task Compile_error_typed_operations()
    {
        var errors = Errors("""
            var timeout = TimeoutPolicy.Create();
            Result<int, Error> a = await timeout.ExecuteAsync(ct => Task.FromResult(Result.Success<int, Error>(1)));
            Result<int, Error> b = await timeout.ExecuteAsync(ct => Task.FromResult(1));
            Result<int, Error> c = await Bulkhead.WithMaxConcurrency(1).ExecuteAsync(ct => Task.FromResult(Result.Success<int, Error>(1)));
            Result<int, Error> d = await Bulkhead.WithMaxConcurrency(1).ExecuteAsync(ct => Task.FromResult(1));
            Result<int, Error> e = CircuitBreaker.WithFailureThreshold(1).Execute(() => Result.Success<int, Error>(1));
            Result<int, Error> f = await ResiliencePolicy.Create<Error>().WithTimeout(TimeSpan.FromSeconds(1)).Build()
                .ExecuteAsync(ct => Task.FromResult(Result.Success<int, Error>(1)));
            Result<int, Error> g = await ResiliencePolicy.Create<Error>().Build().ExecuteAsync(ct => Task.FromResult(1));
            """);

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task Compile_narrow_operations_widened_with_MapError()
    {
        var errors = Errors("""
            Result<int, Error> a = await TimeoutPolicy.Create().ExecuteAsync(ct =>
                Task.FromResult(Result.Failure<int, NotFoundError>(Missing).MapError<Error>(error => error)));
            Result<int, Error> b = await ResiliencePolicy.Create<Error>().WithRetry(r => r.WithMaxAttempts(2)).Build()
                .ExecuteAsync(ct => Task.FromResult(Result.Failure<int, NotFoundError>(Missing)).MapError<int, NotFoundError, Error>(error => error));
            """);

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task Keep_retry_generic_over_narrow_errors()
    {
        var errors = Errors("""
            Result<int, NotFoundError> a = await Retry.WithMaxAttempts(2).ExecuteAsync(ct => Task.FromResult(Result.Failure<int, NotFoundError>(Missing)));
            Result<int, NotFoundError> b = Retry.WithMaxAttempts(2).Execute(() => Result.Failure<int, NotFoundError>(Missing));
            """);

        await Assert.That(errors).IsEmpty();
    }

    [Test]
    public async Task Reject_a_narrow_error_in_the_timeout_policy()
    {
        var errors = Errors("""
            var result = await TimeoutPolicy.Create().ExecuteAsync(ct => Task.FromResult(Result.Failure<int, NotFoundError>(Missing)));
            """);

        await Assert.That(errors).Contains("CS0619");
    }

    [Test]
    public async Task Reject_a_narrow_error_in_the_bulkhead_policy()
    {
        var errors = Errors("""
            var result = await Bulkhead.WithMaxConcurrency(1).ExecuteAsync(ct => Task.FromResult(Result.Failure<int, NotFoundError>(Missing)));
            """);

        await Assert.That(errors).Contains("CS0619");
    }

    [Test]
    public async Task Reject_a_narrow_error_in_the_circuit_breaker()
    {
        var breaker = Errors("""
            var sync = CircuitBreaker.WithFailureThreshold(1).Execute(() => Result.Failure<int, NotFoundError>(Missing));
            """);
        var async = Errors("""
            var result = await CircuitBreaker.WithFailureThreshold(1).ExecuteAsync(ct => Task.FromResult(Result.Failure<int, NotFoundError>(Missing)));
            """);

        await Assert.That(breaker).IsNotEmpty();
        await Assert.That(async).IsNotEmpty();
    }

    [Test]
    public async Task Reject_a_narrow_composite_with_policies_that_create_errors()
    {
        var timeout = Errors("var builder = ResiliencePolicy.Create<NotFoundError>().WithTimeout(TimeSpan.FromSeconds(1));");
        var retry = Errors("var builder = ResiliencePolicy.Create<NotFoundError>().WithRetry(r => r.WithTimeout(TimeSpan.FromSeconds(1)));");
        var breaker = Errors("var builder = ResiliencePolicy.Create<NotFoundError>().WithCircuitBreaker(b => b);");
        var bulkhead = Errors("var builder = ResiliencePolicy.Create<NotFoundError>().WithBulkhead(b => b);");

        await Assert.That(timeout).Contains("CS1929");
        await Assert.That(retry).Contains("CS1929");
        await Assert.That(breaker).Contains("CS1929");
        await Assert.That(bulkhead).Contains("CS1929");
    }

    [Test]
    public async Task Not_wrap_a_narrow_result_as_a_plain_value_in_the_composite()
    {
        var errors = Errors("""
            var policy = ResiliencePolicy.Create<Error>().WithTimeout(TimeSpan.FromSeconds(1)).Build();
            var result = await policy.ExecuteAsync(ct => Task.FromResult(Result.Failure<int, NotFoundError>(Missing)));
            """);

        await Assert.That(errors).Contains("CS0619");
    }
}
