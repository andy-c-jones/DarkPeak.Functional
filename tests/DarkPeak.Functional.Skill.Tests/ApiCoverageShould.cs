using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace DarkPeak.Functional.Skill.Tests;

public sealed class ApiCoverageShould
{
    static string AllowListFile => Path.Combine(SkillRepo.Root, "tests", "DarkPeak.Functional.Skill.Tests", "api-coverage-allowlist.txt");

    static string SkillText => string.Join(
        Environment.NewLine,
        SkillRepo.SkillMarkdownFiles().Select(File.ReadAllText));

    static string ErasedName(string name)
    {
        var tick = name.IndexOf('`', StringComparison.Ordinal);
        return tick < 0 ? name : name[..tick];
    }

    // Top-level public types, and the public static methods of static classes plus any extension method.
    static IEnumerable<(string Package, string Name, string Kind)> PublicApi() =>
        from assembly in SkillRepo.PackageAssemblies()
        from type in assembly.GetTypes().Where(type => type.IsPublic)
        from member in Members(type)
        select (assembly.GetName().Name!, member.Name, member.Kind);

    static IEnumerable<(string Name, string Kind)> Members(Type type)
    {
        yield return (ErasedName(type.Name), "type");

        var isStatic = type.IsAbstract && type.IsSealed;
        var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(method => !method.IsSpecialName && !method.Name.Contains('<', StringComparison.Ordinal) && !method.Name.Contains('$', StringComparison.Ordinal))
            .Where(method => isStatic || method.IsDefined(typeof(ExtensionAttribute), inherit: false));

        foreach (var method in methods)
        {
            yield return (method.Name, "method");
        }
    }

    static bool Mentions(string text, string name) =>
        Regex.IsMatch(text, $@"(?<![A-Za-z0-9_]){Regex.Escape(name)}(?![A-Za-z0-9_])");

    static HashSet<string> AllowList() =>
        File.ReadAllLines(AllowListFile)
            .Select(line => line.Split('#')[0].Trim())
            .Where(line => line.Length > 0)
            .ToHashSet(StringComparer.Ordinal);

    [Test]
    public async Task Cover_every_referenced_package_in_the_skill_or_the_allow_list()
    {
        var text = SkillText;
        var allowed = AllowList();

        var problems = PublicApi()
            .Where(api => !Mentions(text, api.Name) && !allowed.Contains(api.Name))
            .GroupBy(api => (api.Package, api.Name, api.Kind))
            .Select(group => $"{group.Key.Package}: public {group.Key.Kind} '{group.Key.Name}' is not mentioned in SKILL.md or references/*.md. Document it in the package's reference (API index line) or add it to api-coverage-allowlist.txt with a reason.")
            .Order(StringComparer.Ordinal)
            .ToList();

        await SkillRepo.AssertNoProblems(problems);
    }

    [Test]
    public async Task Keep_the_allow_list_free_of_stale_entries()
    {
        var text = SkillText;
        var api = PublicApi().Select(member => member.Name).ToHashSet(StringComparer.Ordinal);

        var problems = AllowList()
            .Where(entry => !api.Contains(entry) || Mentions(text, entry))
            .Select(entry => api.Contains(entry)
                ? $"'{entry}' is now documented in the skill; remove it from api-coverage-allowlist.txt."
                : $"'{entry}' no longer exists in the public API; remove it from api-coverage-allowlist.txt.")
            .Order(StringComparer.Ordinal)
            .ToList();

        await SkillRepo.AssertNoProblems(problems);
    }

    [Test]
    public async Task Reference_every_package_under_src_from_the_skill_test_project()
    {
        var referenced = SkillRepo.ReferencedPackages().ToHashSet(StringComparer.Ordinal);

        var missing = SkillRepo.SourcePackages()
            .Where(package => !referenced.Contains(package))
            .Select(package => $"{package} is not ProjectReferenced by DarkPeak.Functional.Skill.Tests.csproj, so its API is not checked against the skill.");
        var stale = referenced
            .Where(package => !SkillRepo.SourcePackages().Contains(package))
            .Select(package => $"DarkPeak.Functional.Skill.Tests.csproj references {package}, which is not a project under src/.");

        await SkillRepo.AssertNoProblems([.. missing, .. stale]);
    }
}
