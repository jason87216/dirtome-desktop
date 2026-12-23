using DirTome.Core.Rules;
using System.Text.Json;

namespace DirTome.Core.Tests;

public class ContractTests
{
    private static readonly string RulesRoot = ResolveRulesRoot();

    private static string ResolveRulesRoot()
    {
        foreach (var sibling in new[] { "dirtome", "folderatlas-rules" })
        {
            var candidate = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../", sibling));
            if (Directory.Exists(candidate)) return candidate;
        }
        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../dirtome"));
    }
    private static readonly JsonElement Fixture = JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllText(Path.Combine(RulesRoot, "tests/fixtures/windows-v1-cases.json")));
    internal static readonly IReadOnlyList<Rule> Bundle = RuleBundleLoader.LoadGzip(
        Path.Combine(RulesRoot, "dist", RuleBundleLoader.FileName));

    public static IEnumerable<object[]> Cases(string group, int minCount, bool exact = false)
    {
        var rows = Fixture.GetProperty(group);
        if (exact) Assert.Equal(minCount, rows.GetArrayLength());
        else Assert.True(rows.GetArrayLength() >= minCount, $"Expected at least {minCount} cases in {group}, got {rows.GetArrayLength()}.");
        return rows.EnumerateArray().Select(row => new object[]
        {
            row.TryGetProperty("name", out var name) ? name.GetString()! :
                $"{Value(row, "required_by")}-{Value(row, "user_data")}-{Value(row, "recovery")}", row.GetRawText()
        });
    }

    private static string Value(JsonElement row, string key) => row.GetProperty(key).GetString()!;

    [Theory, MemberData(nameof(Cases), "truth_table_cases", 48, true)]
    public void TruthTable(string name, string json)
    {
        var row = JsonSerializer.Deserialize<JsonElement>(json);
        var facts = new Facts(Value(row, "required_by"), Value(row, "user_data"), Value(row, "recovery"));
        Assert.Equal(name, $"{facts.RequiredBy}-{facts.UserData}-{facts.Recovery}");
        var result = SafetyLightDeriver.DeriveLight(facts);
        Assert.Equal(Value(row, "expected_light"), result.Light.ToString().ToLowerInvariant());
        Assert.Equal(Value(row, "expected_reason_code"), result.ReasonCode);
    }

    [Theory, MemberData(nameof(Cases), "match_cases", 21, false), MemberData(nameof(Cases), "fail_closed_cases", 2, false)]
    public void Match(string name, string json)
    {
        var row = JsonSerializer.Deserialize<JsonElement>(json);
        Assert.Equal(name, Value(row, "name"));
        var normal = !row.TryGetProperty("bundle", out var bundle);
        var fs = new MemoryFileSystemView(Fixture.GetProperty("fs_children").Deserialize<Dictionary<string, string[]>>(),
            (row.TryGetProperty("unreadable_dirs", out var dirs) ? dirs : Fixture.GetProperty("unreadable_dirs")).Deserialize<string[]>(),
            Fixture.GetProperty("reparse_points").Deserialize<string[]>());
        var matcher = new RuleMatcher(normal ? Bundle : RuleBundleLoader.Load(bundle),
            Fixture.GetProperty("known_folders").Deserialize<Dictionary<string, string>>()!, fs);
        var result = matcher.Evaluate(Value(row, normal ? "path" : "target_path"));
        Assert.Equal(Value(row, "expected_light"), result.Light.ToString().ToLowerInvariant());
        if (row.TryGetProperty("expected_rule_id", out var ruleId)) Assert.Equal(ruleId.GetString(), result.PrimaryRule?.Id);
        if (row.TryGetProperty("expected_reason_code", out var code)) Assert.Equal(code.GetString(), result.ReasonCode);
        if (row.TryGetProperty("expected_inherited_from", out var from)) Assert.Equal(from.GetString(), result.InheritedFrom);
        if (row.TryGetProperty("expect_parent_hint_contains", out var hint)) Assert.Contains(hint.GetString()!, result.ParentHint);
    }
}
