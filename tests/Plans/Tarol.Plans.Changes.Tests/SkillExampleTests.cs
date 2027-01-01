namespace Tarol.Plans.Changes.Tests;

/// <summary>The example of skills/tarol-plans/SKILL.md is this project's code: every line of it compiles and runs here.</summary>
public sealed class SkillExampleTests
{
    // artifacts/bin/<project>/<configuration>/: CI maps source paths to /_/ (deterministic builds), so not [CallerFilePath]
    private static readonly string Root = Path.Combine(AppContext.BaseDirectory, "../../../..");

    private static string Read(string path) => File.ReadAllText(Path.Combine(Root, path));

    [Fact]
    public void Every_line_of_the_skill_s_example_Should_be_tested_code()
    {
        var tested = Read("tests/Plans/Tarol.Plans.Changes.Tests/Domain.cs") + Read("tests/Plans/Tarol.Plans.Changes.Tests/Pictures.cs");
        string[] lines = [.. Read("src/Plans/Tarol.Plans/skills/tarol-plans/SKILL.md").Split("```csharp").Skip(1).SelectMany(static b => b[..b.IndexOf("```", StringComparison.Ordinal)].Split('\n'))
            .Select(static l => l.Trim()).Where(static l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal))];

        lines.Length.ShouldBeGreaterThan(50);
        lines.Where(l => !tested.Contains(l, StringComparison.Ordinal)).ShouldBeEmpty();
    }

    [Fact]
    public void The_README_Should_name_as_many_codes_as_there_are()
        => Read("src/Plans/Tarol.Plans/README.md").ShouldContain($"the {typeof(PlanErrors).GetFields().Length} codes");
}
