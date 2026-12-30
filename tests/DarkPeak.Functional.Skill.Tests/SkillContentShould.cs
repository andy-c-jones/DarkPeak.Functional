using System.Text.RegularExpressions;

namespace DarkPeak.Functional.Skill.Tests;

public sealed partial class SkillContentShould
{
    const int MaxSkillLines = 250;

    static string SkillText => File.ReadAllText(SkillRepo.SkillFile);

    static IEnumerable<string> FrontmatterLines()
    {
        var lines = SkillText.ReplaceLineEndings("\n").Split('\n');
        return lines.Skip(1).TakeWhile(line => line != "---");
    }

    static string FrontmatterValue(string key) =>
        FrontmatterLines().Where(line => line.StartsWith(key + ":", StringComparison.Ordinal))
            .Select(line => line[(key.Length + 1)..].Trim())
            .SingleOrDefault() ?? string.Empty;

    [Test]
    public async Task Start_with_frontmatter_that_names_the_skill_after_its_folder()
    {
        await Assert.That(SkillText.StartsWith("---", StringComparison.Ordinal)).IsTrue();
        await Assert.That(FrontmatterValue("name")).IsEqualTo(SkillRepo.SkillName);
        await Assert.That(Path.GetFileName(SkillRepo.SkillDirectory)).IsEqualTo(SkillRepo.SkillName);
    }

    [Test]
    public async Task Keep_the_description_within_host_limits_and_valid_as_plain_yaml()
    {
        var description = FrontmatterValue("description");

        await Assert.That(description.Length).IsBetween(200, 1024);
        await Assert.That(description.Contains(": ", StringComparison.Ordinal)).IsFalse();
        await Assert.That(description.Contains(" #", StringComparison.Ordinal)).IsFalse();
        await Assert.That(description).Contains("whenever C# is being written or changed");
    }

    [Test]
    public async Task Stay_compact_because_it_loads_on_every_csharp_task()
    {
        var lines = SkillText.ReplaceLineEndings("\n").Split('\n').Length;

        await Assert.That(lines).IsLessThanOrEqualTo(MaxSkillLines);
    }

    [Test]
    public async Task Resolve_every_relative_link()
    {
        var problems = new List<string>();
        foreach (var file in SkillRepo.SkillMarkdownFiles())
        {
            foreach (Match link in MarkdownLink().Matches(File.ReadAllText(file)))
            {
                var target = link.Groups["target"].Value.Split('#')[0];
                if (target.Length == 0 || target.Contains("://", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!File.Exists(Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, target))))
                {
                    problems.Add($"{SkillRepo.Relative(file)} links to missing '{target}'.");
                }
            }
        }

        await SkillRepo.AssertNoProblems(problems);
    }

    [Test]
    public async Task Link_every_reference_file_from_the_skill()
    {
        var skill = SkillText;
        var problems = Directory.GetFiles(SkillRepo.ReferencesDirectory, "*.md")
            .Select(Path.GetFileName)
            .Where(name => !skill.Contains($"references/{name}", StringComparison.Ordinal))
            .Select(name => $"references/{name} is not linked from SKILL.md.")
            .ToList();

        await SkillRepo.AssertNoProblems(problems);
    }

    [Test]
    public async Task Quote_code_only_from_compiled_examples()
    {
        var examples = SkillRepo.ExampleFiles().Select(file => SkillRepo.Normalize(File.ReadAllText(file))).ToList();
        var problems = new List<string>();

        foreach (var file in SkillRepo.SkillMarkdownFiles())
        {
            foreach (Match block in CSharpFence().Matches(File.ReadAllText(file)))
            {
                var code = SkillRepo.Normalize(block.Groups["code"].Value);
                if (!examples.Any(example => example.Contains(code, StringComparison.Ordinal)))
                {
                    var firstLine = block.Groups["code"].Value.Trim().Split('\n')[0].Trim();
                    problems.Add($"{SkillRepo.Relative(file)}: the csharp block starting '{firstLine}' is not a verbatim excerpt of examples/*.cs. Fix the example or mark the block ```text.");
                }
            }
        }

        await SkillRepo.AssertNoProblems(problems);
    }

    [Test]
    public async Task Give_every_package_a_row_in_the_index_that_links_its_reference()
    {
        var rows = SkillText.ReplaceLineEndings("\n").Split('\n').Where(line => line.StartsWith('|')).ToList();
        var problems = new List<string>();

        foreach (var package in SkillRepo.SourcePackages())
        {
            var mention = new Regex($@"(?<![\w.]){Regex.Escape(package)}(?![\w]|\.[A-Za-z])");
            var linked = rows
                .Where(row => mention.IsMatch(row))
                .SelectMany(row => MarkdownLink().Matches(row).Select(link => link.Groups["target"].Value))
                .Any(target => target.StartsWith("references/", StringComparison.Ordinal)
                    && File.Exists(Path.Combine(SkillRepo.SkillDirectory, target)));

            if (!linked)
            {
                problems.Add($"{package} needs a row in the SKILL.md 'Already exists' table that names it and links a references/*.md file.");
            }
        }

        await SkillRepo.AssertNoProblems(problems);
    }

    [Test]
    public async Task Describe_the_final_api_of_each_reference_in_an_api_index_line()
    {
        var problems = Directory.GetFiles(SkillRepo.ReferencesDirectory, "*.md")
            .Where(file => Path.GetFileName(file) != "style.md")
            .Where(file => !File.ReadAllText(file).Contains("API index:", StringComparison.Ordinal))
            .Select(file => $"{SkillRepo.Relative(file)} has no 'API index:' line.")
            .ToList();

        await SkillRepo.AssertNoProblems(problems);
    }

    [GeneratedRegex(@"\]\((?<target>[^)\s]+)\)")]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"```csharp\r?\n(?<code>.*?)```", RegexOptions.Singleline)]
    private static partial Regex CSharpFence();
}
