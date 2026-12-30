using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace DarkPeak.Functional.Skill.Tests;

internal static partial class SkillRepo
{
    public const string MarketplaceName = "darkpeak-functional";
    public const string PluginName = "darkpeak-functional";
    public const string SkillName = "darkpeak-functional";

    public static string Root { get; } = FindRoot();

    public static string PluginDirectory => Path.Combine(Root, "plugins", PluginName);

    public static string SkillDirectory => Path.Combine(PluginDirectory, "skills", SkillName);

    public static string ReferencesDirectory => Path.Combine(SkillDirectory, "references");

    public static string ExamplesDirectory => Path.Combine(SkillDirectory, "examples");

    public static string SkillFile => Path.Combine(SkillDirectory, "SKILL.md");

    public static string TestProjectFile => Path.Combine(Root, "tests", "DarkPeak.Functional.Skill.Tests", "DarkPeak.Functional.Skill.Tests.csproj");

    public static IReadOnlyList<string> SkillMarkdownFiles() =>
        [SkillFile, .. Directory.GetFiles(ReferencesDirectory, "*.md").Order(StringComparer.Ordinal)];

    public static IReadOnlyList<string> ExampleFiles() =>
        [.. Directory.GetFiles(ExamplesDirectory, "*.cs", SearchOption.AllDirectories).Order(StringComparer.Ordinal)];

    public static string Relative(string path) => Path.GetRelativePath(Root, path).Replace('\\', '/');

    // Every package under src/ (project file name, which is also its package id).
    public static IReadOnlyList<string> SourcePackages() =>
        [.. Directory.GetDirectories(Path.Combine(Root, "src"))
            .Select(directory => Path.GetFileName(directory))
            .Where(name => File.Exists(Path.Combine(Root, "src", name, name + ".csproj")))
            .Order(StringComparer.Ordinal)];

    // Projects the test project references; these are the assemblies the drift tests reflect over.
    public static IReadOnlyList<string> ReferencedPackages() =>
        [.. XDocument.Load(TestProjectFile)
            .Descendants("ProjectReference")
            .Select(element => (string?)element.Attribute("Include"))
            .OfType<string>()
            .Select(include => Path.GetFileNameWithoutExtension(include.Replace('\\', '/')))
            .Order(StringComparer.Ordinal)];

    public static IReadOnlyList<System.Reflection.Assembly> PackageAssemblies() =>
        [.. ReferencedPackages().Select(name => System.Reflection.Assembly.Load(name))];

    public static string Normalize(string text) => Whitespace().Replace(text, " ").Trim();

    public static async Task AssertNoProblems(IReadOnlyCollection<string> problems) =>
        await Assert.That(problems.Count == 0 ? string.Empty : Environment.NewLine + "- " + string.Join(Environment.NewLine + "- ", problems))
            .IsEmpty();

    static string FindRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "DarkPeak.Functional.slnx")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName
            ?? throw new InvalidOperationException("DarkPeak.Functional.slnx was not found above " + AppContext.BaseDirectory);
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
