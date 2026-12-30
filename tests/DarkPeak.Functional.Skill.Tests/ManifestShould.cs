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
    public async Task Not_switch_the_skill_on_for_contributors_of_this_repository()
    {
        var problems = new List<string>();
        foreach (var directory in new[] { ".github/skills", ".claude/skills", ".agents/skills" })
        {
            if (Directory.Exists(Path.Combine(SkillRepo.Root, directory)))
            {
                problems.Add($"{directory} would enable the skill for everyone working in this repository.");
            }
        }

        var settings = Path.Combine(SkillRepo.Root, ".github", "copilot", "settings.json");
        if (File.Exists(settings) && File.ReadAllText(settings).Contains(SkillRepo.PluginName, StringComparison.Ordinal))
        {
            problems.Add(".github/copilot/settings.json must not enable the plugin; the skill is opt-in for consumers.");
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
