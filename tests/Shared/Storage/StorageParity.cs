namespace DarkPeak.Functional.Storage.Tests.Shared;

/// <summary>
/// Opt-in switches for the parity tests that run the contract suite against a real cloud account. Nothing here is
/// read unless <see cref="IsEnabled"/> is true, so an ordinary <c>dotnet test</c> never touches a cloud.
/// </summary>
public static class StorageParity
{
    /// <summary>The variable that opts in to parity runs: set it to <c>1</c> or <c>true</c>.</summary>
    public const string EnableVariable = "DARKPEAK_STORAGE_PARITY";

    /// <summary>The variable that names the run, so concurrent runs and their cleanup stay apart.</summary>
    public const string RunIdVariable = "DARKPEAK_STORAGE_PARITY_RUN_ID";

    /// <summary>Gets whether the parity run is enabled.</summary>
    public static bool IsEnabled =>
        Environment.GetEnvironmentVariable(EnableVariable) is "1" or "true" or "True" or "TRUE";

    /// <summary>
    /// Gets the prefix every parity run writes under: <c>parity/&lt;run id&gt;/</c>. A cleanup step deletes exactly
    /// this prefix.
    /// </summary>
    public static StoragePrefix Prefix { get; } = StoragePrefix.Parse(
        $"parity/{Environment.GetEnvironmentVariable(RunIdVariable) ?? Guid.NewGuid().ToString("N")}/").GetValueOrThrow();

    /// <summary>Reads a required setting, such as a container name, and fails with its name when it is missing.</summary>
    public static string Require(string variable) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value
            ? value
            : throw new InvalidOperationException($"Set {variable} to run the parity tests.");

    /// <summary>Reads an optional setting.</summary>
    public static string? Optional(string variable) =>
        Environment.GetEnvironmentVariable(variable) is { Length: > 0 } value ? value : null;
}
