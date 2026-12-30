using System.Text.Json;
using System.Text.RegularExpressions;

namespace DarkPeak.Functional.Skill.Tests;

public sealed partial class ManifestShould
{
    static readonly string[] AgentPluginsFields =
        ["$schema", "name", "version", "description", "author", "homepage", "repository", "license", "keywords", "extensions"];

    static string CopilotCatalog => Path.Combine(SkillRepo.Root, ".github", "plugin", "marketplace.json");

    static string ClaudeCatalog => Path.Combine(SkillRepo.Root, ".claude-plugin", "marketplace.json");

    static string AgentPluginManifest => Path.Combine(SkillRepo.PluginDirectory, "plugin.json");

    static string ClaudePluginManifest => Path.Combine(SkillRepo.PluginDirectory, ".claude-plugin", "plugin.json");

    static string SettingsFile => Path.Combine(SkillRepo.Root, ".github", "copilot", "settings.json");

    // "https://github.com/owner/repo(.git)" -> "owner/repo"
    static string GitHubRepository(string url)
    {
        var path = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.AbsolutePath.Trim('/') : string.Empty;
        return path.EndsWith(".git", StringComparison.Ordinal) ? path[..^4] : path;
    }

    static JsonElement Read(string path) => JsonDocument.Parse(File.ReadAllText(path)).RootElement;

    static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) ? value.GetString() ?? string.Empty : string.Empty;

    [Test]
    public async Task Publish_the_same_plugins_in_the_copilot_and_claude_catalogs()
    {
        var copilot = Read(CopilotCatalog);
        var claude = Read(ClaudeCatalog);

        await Assert.That(Text(copilot, "name")).IsEqualTo(SkillRepo.MarketplaceName);
        await Assert.That(Text(claude, "name")).IsEqualTo(SkillRepo.MarketplaceName);
        await Assert.That(Text(copilot.GetProperty("owner"), "name")).IsNotEmpty();
        await Assert.That(Text(claude.GetProperty("owner"), "name")).IsNotEmpty();
        await Assert.That(copilot.GetProperty("plugins").GetRawText()).IsEqualTo(claude.GetProperty("plugins").GetRawText());
    }

    [Test]
    public async Task Resolve_every_catalog_entry_to_a_plugin_with_a_skill()
    {
        var problems = new List<string>();
        foreach (var plugin in Read(CopilotCatalog).GetProperty("plugins").EnumerateArray())
        {
            var name = Text(plugin, "name");
            var source = Text(plugin, "source");
            var directory = Path.GetFullPath(Path.Combine(SkillRepo.Root, source));

            if (!NamePattern().IsMatch(name) || name.Length > 64)
            {
                problems.Add($"Plugin name '{name}' must be kebab-case, at most 64 characters.");
            }

            if (Text(plugin, "description").Length is 0 or > 1024)
            {
                problems.Add($"Plugin '{name}' needs a description of at most 1024 characters.");
            }

            if (!Directory.Exists(directory))
            {
                problems.Add($"Plugin '{name}' source '{source}' does not exist.");
                continue;
            }

            foreach (var required in new[] { "plugin.json", Path.Combine(".claude-plugin", "plugin.json") })
            {
                if (!File.Exists(Path.Combine(directory, required)))
                {
                    problems.Add($"Plugin '{name}' is missing {required}.");
                }
            }

            if (Directory.Exists(Path.Combine(directory, "skills")))
            {
                problems.AddRange(Directory.GetDirectories(Path.Combine(directory, "skills"))
                    .Where(skill => !File.Exists(Path.Combine(skill, "SKILL.md")))
                    .Select(skill => $"Skill directory {Path.GetFileName(skill)} has no SKILL.md."));
            }
        }

        await SkillRepo.AssertNoProblems(problems);
    }

    [Test]
    public async Task Keep_the_two_plugin_manifests_in_sync()
    {
        var agentPlugin = Read(AgentPluginManifest);
        var claudePlugin = Read(ClaudePluginManifest);

        await Assert.That(Text(agentPlugin, "$schema")).IsEqualTo("https://agent-plugins.org/schemas/1.0.0/plugin.schema.json");
        await Assert.That(Text(agentPlugin, "name")).IsEqualTo(SkillRepo.PluginName);
        await Assert.That(Text(claudePlugin, "name")).IsEqualTo(SkillRepo.PluginName);
        await Assert.That(Text(claudePlugin, "version")).IsEqualTo(Text(agentPlugin, "version"));
        await Assert.That(Text(claudePlugin, "description")).IsEqualTo(Text(agentPlugin, "description"));
        await Assert.That(SemVer().IsMatch(Text(agentPlugin, "version"))).IsTrue();

        foreach (var catalog in new[] { CopilotCatalog, ClaudeCatalog })
        {
            var entry = Read(catalog).GetProperty("plugins").EnumerateArray().Single(plugin => Text(plugin, "name") == SkillRepo.PluginName);
            await Assert.That(Text(entry, "version")).IsEqualTo(Text(agentPlugin, "version"));
        }

        var unknown = agentPlugin.EnumerateObject().Select(property => property.Name).Except(AgentPluginsFields);
        await Assert.That(string.Join(", ", unknown)).IsEmpty();
    }

    [Test]
    public async Task Enable_the_plugin_for_this_repository_through_the_copilot_settings_file()
    {
        var problems = new List<string>();
        var catalog = Read(CopilotCatalog);
        var catalogName = Text(catalog, "name");
        var repository = GitHubRepository(Text(Read(AgentPluginManifest), "repository"));

        if (GitHubRepository(Text(Read(ClaudePluginManifest), "repository")) != repository)
        {
            problems.Add("The two plugin manifests name different repositories.");
        }

        if (!File.Exists(SettingsFile))
        {
            await SkillRepo.AssertNoProblems([$"{SkillRepo.Relative(SettingsFile)} is missing; it enables the plugin for sessions in this repository."]);
            return;
        }

        var settings = Read(SettingsFile);

        if (settings.TryGetProperty("extraKnownMarketplaces", out var marketplaces) && marketplaces.ValueKind == JsonValueKind.Object)
        {
            var entries = marketplaces.EnumerateObject().ToList();
            if (entries.Count != 1 || entries[0].Name != catalogName)
            {
                problems.Add($"extraKnownMarketplaces must contain exactly '{catalogName}', the name in marketplace.json.");
            }

            foreach (var entry in entries.Where(entry => entry.Name == catalogName))
            {
                var source = entry.Value.TryGetProperty("source", out var found) ? found : default;
                if (source.ValueKind != JsonValueKind.Object || Text(source, "source") != "github" || Text(source, "repo") != repository)
                {
                    problems.Add($"The '{catalogName}' marketplace must use source 'github' and repo '{repository}'.");
                }
            }
        }
        else
        {
            problems.Add("extraKnownMarketplaces is missing.");
        }

        var pluginId = $"{SkillRepo.PluginName}@{catalogName}";
        if (settings.TryGetProperty("enabledPlugins", out var enabled) && enabled.ValueKind == JsonValueKind.Object)
        {
            var entries = enabled.EnumerateObject().ToList();
            if (entries.Count != 1 || entries[0].Name != pluginId || entries[0].Value.ValueKind != JsonValueKind.True)
            {
                problems.Add($"enabledPlugins must contain exactly '{pluginId}': true.");
            }
        }
        else
        {
            problems.Add("enabledPlugins is missing.");
        }

        if (!catalog.GetProperty("plugins").EnumerateArray().Any(plugin => Text(plugin, "name") == SkillRepo.PluginName))
        {
            problems.Add($"The catalog has no plugin named '{SkillRepo.PluginName}', so '{pluginId}' cannot resolve.");
        }

        await SkillRepo.AssertNoProblems(problems);
    }

    [Test]
    public async Task Not_copy_the_skill_into_the_repository_skill_directories()
    {
        var problems = new List<string>();
        foreach (var directory in new[] { ".github/skills", ".claude/skills", ".agents/skills" })
        {
            if (Directory.Exists(Path.Combine(SkillRepo.Root, directory)))
            {
                problems.Add($"{directory} would load a second copy of the skill next to the plugin that .github/copilot/settings.json enables.");
            }
        }

        await SkillRepo.AssertNoProblems(problems);
    }

    [Test]
    public async Task Tell_readers_in_the_readme_that_the_skill_triggers_on_all_csharp()
    {
        var readme = File.ReadAllText(Path.Combine(SkillRepo.Root, "README.md"));

        await Assert.That(readme).Contains("triggers on all C#");
        await Assert.That(readme).Contains("copilot plugin marketplace add andy-c-jones/DarkPeak.Functional");
        await Assert.That(readme).Contains($"{SkillRepo.PluginName}@{SkillRepo.MarketplaceName}");
    }

    [GeneratedRegex(@"^[a-z0-9]([a-z0-9.-]*[a-z0-9])?$")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$")]
    private static partial Regex SemVer();
}
