namespace DarkPeak.Functional.Messaging.AzureServiceBus.Tests;

/// <summary>
/// Keeps the real-broker contract away from a real namespace. The suite deletes whatever it finds in its queues and their dead-letter queues
/// when a test ends, so it may only ever run against a disposable Service Bus emulator: a connection string that is not the development emulator
/// on this machine is refused, and the run fails rather than being skipped.
/// </summary>
internal static class EmulatorGuard
{
    private static readonly string[] LocalHosts = ["localhost", "127.0.0.1"];

    /// <summary>Gets why a connection string may not be used by the suite, or <c>null</c> when it is the local development emulator.</summary>
    /// <param name="connectionString">The connection string; its text is never echoed, because it carries a key.</param>
    public static string? Refusal(string connectionString)
    {
        var properties = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in connectionString.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var separator = part.IndexOf('=');
            if (separator <= 0)
                return "the connection string is not a list of key=value pairs";

            var key = part[..separator].Trim();
            if (!properties.TryGetValue(key, out var values))
                properties[key] = values = [];

            values.Add(part[(separator + 1)..].Trim());
        }

        if (!Single(properties, "UseDevelopmentEmulator", out var development) || !string.Equals(development, "true", StringComparison.OrdinalIgnoreCase))
            return "it does not say UseDevelopmentEmulator=true exactly once";

        if (!Single(properties, "Endpoint", out var endpoint))
            return "it does not name exactly one Endpoint";

        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !string.Equals(uri.Scheme, "sb", StringComparison.OrdinalIgnoreCase))
            return "its Endpoint is not an sb:// address";

        return LocalHosts.Contains(uri.Host, StringComparer.OrdinalIgnoreCase)
            ? null
            : "its Endpoint is not on this machine (localhost or 127.0.0.1)";
    }

    /// <summary>Throws when the connection string is not the local development emulator.</summary>
    /// <param name="connectionString">The connection string.</param>
    public static void ThrowUnlessEmulator(string connectionString)
    {
        if (Refusal(connectionString) is { } reason)
        {
            throw new InvalidOperationException(
                $"{RealServiceBusHarness.ConnectionStringVariable} is refused: {reason}. The contract suite drains the queues it uses, so it only runs against a disposable Service Bus emulator, never a live namespace.");
        }
    }

    private static bool Single(Dictionary<string, List<string>> properties, string key, out string value)
    {
        if (properties.TryGetValue(key, out var values) && values.Count == 1)
        {
            value = values[0];
            return true;
        }

        value = "";
        return false;
    }
}
