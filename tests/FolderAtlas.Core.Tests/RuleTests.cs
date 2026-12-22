using System.IO.Compression;
using FolderAtlas.Core.Rules;
using FolderAtlas.Core.Win32;

namespace FolderAtlas.Core.Tests;

public class RuleTests
{
    private const string Json = """
        {"schema":1,"rules":[{"id":"app.cache","match":{"paths":["**/Cache"]},
        "facts":{"required_by":"none","user_data":"false","recovery":"automatic"},
        "text":{"name":"快取","future":"ok"},"sources":["file:///data","https://example.org/"]}]}
        """;
    private static Rule Green => RuleBundleLoader.Load(Json).Single();
    private static readonly Dictionary<string, string> Folders = new() { ["UserProfile"] = "D:/Profiles/Example" };

    [Fact]
    public void CurrentArtifactAndTextExtensionsAreAccepted()
    {
        Assert.NotEmpty(ContractTests.Bundle);
        Assert.All(ContractTests.Bundle, rule => Assert.False(rule.DisabledFailClosed, rule.Id));
        Assert.False(Green.DisabledFailClosed);
        Assert.Equal("https://example.org/", Assert.Single(Green.Sources));
    }

    [Theory]
    [InlineData("\"id\":", "\"light\":\"green\",\"id\":")]
    [InlineData("\"paths\":", "\"future\":[],\"paths\":")]
    [InlineData("\"required_by\":", "\"future\":\"a\",\"required_by\":")]
    [InlineData("\"false\"", "false")]
    [InlineData("\"automatic\"", "\"foo\"")]
    [InlineData("\"id\":", "\"applies_to\":\"subtree\",\"id\":")]
    [InlineData("\"id\":", "\"applies_to\":\"future\",\"id\":")]
    public void DisabledRuleBlocksGreenButNotRed(string before, string after)
    {
        var disabled = Assert.Single(RuleBundleLoader.Load(Json.Replace(before, after)));
        Assert.True(disabled.DisabledFailClosed);
        var other = Green with { Id = "app.other" };
        var fs = new MemoryFileSystemView();
        var result = new RuleMatcher([other, disabled], Folders, fs).Evaluate("D:/Cache");
        Assert.Equal("FAIL_CLOSED_RULE", result.ReasonCode);
        Assert.Equal(2, result.Conflicts.Count);
        var red = other with { Facts = new("system", "unknown", "unknown") };
        Assert.Equal(SafetyLight.Red, new RuleMatcher([disabled, red], Folders, fs).Evaluate("D:/Cache").Light);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("[42]")]
    [InlineData("[\"**/ok\",\"{Bogus}/X\"]")]
    [InlineData("[\"//server/path\"]")]
    [InlineData("[\"C:/dir/../path\"]")]
    [InlineData("[\"C:/**/test\"]")]
    public void RejectUnparseablePaths(string paths) =>
        Assert.Throws<InvalidDataException>(() => RuleBundleLoader.Load(Json.Replace("[\"**/Cache\"]", paths)));

    [Fact]
    public void SpecificityTieBreakAndRedSubtreeOverridesLooserDirectMatch()
    {
        Rule Pattern(string id, string pattern) => Green with { Id = id, Match = Green.Match with { Paths = [pattern] } };
        var red = Pattern("app.red", "D:/Protected") with { AppliesTo = "subtree", Facts = new("system", "true", "unknown") };
        var matcher = new RuleMatcher([red, Green, Pattern("a.suffix", "**/Test/Cache"),
            Pattern("a.wild", "D:/*/C?che"), Pattern("z.anchor", "D:/Test/C?che"), Pattern("b.anchor", "D:/Test/C?che")],
            Folders, new MemoryFileSystemView());
        var winner = matcher.Evaluate("d:/TEST/CACHE");
        Assert.Equal("b.anchor", winner.PrimaryRule?.Id);
        Assert.Equal(5, winner.AllMatchedRuleIds.Count);

        var overridden = matcher.Evaluate("D:/Protected/Cache");
        Assert.Equal(SafetyLight.Red, overridden.Light);
        Assert.Equal("INHERITED_RED_SUBTREE", overridden.ReasonCode);
        Assert.Equal("app.red", overridden.InheritedFrom);
        Assert.Contains("app.cache", overridden.AllMatchedRuleIds);

        Assert.Equal("INHERITED_RED_SUBTREE", matcher.Evaluate("D:/Protected/Other").ReasonCode);
        Assert.Equal("HARD_PROTECTED", matcher.Evaluate("D:/Profiles").ReasonCode);
        Assert.Equal("NO_RULE", matcher.Evaluate("D:/Profiles2").ReasonCode);
    }

    [Fact]
    public void FalseConditionBeatsUnknownAndCloudIsUnreadable()
    {
        var rule = Green with { Match = Green.Match with { ParentContains = ["App"], SelfContains = ["File"] } };
        var fs = new MemoryFileSystemView(new Dictionary<string, string[]> { ["C:/A"] = ["app"] },
            cloudOnly: ["C:/A/Cache", "C:/B/Cache"]);
        var matcher = new RuleMatcher([rule], Folders, fs);
        Assert.Equal("CONDITION_UNREADABLE", matcher.Evaluate("C:/A/Cache").ReasonCode);
        Assert.Equal("NO_RULE", matcher.Evaluate("C:/B/Cache").ReasonCode);
    }

    [Theory]
    [InlineData(@"\\?\C:\a\\b\", "C:/a/b")]
    [InlineData(@"d:\", "D:/")]
    [InlineData(@"\\.\disk", null)]
    [InlineData(@"\\?\UNC\host\share", null)]
    [InlineData(@"\\host\share", null)]
    [InlineData(@"C:\a\..\b", null)]
    public void Normalization(string input, string? expected) =>
        Assert.Equal(expected, WindowsPathHelper.NormalizePath(input));

    [Fact]
    public void RejectOversizedInputAndExpansion()
    {
        var path = Path.Combine(AppContext.BaseDirectory, Guid.NewGuid() + ".gz");
        try
        {
            using (var file = File.Create(path)) file.SetLength(8 * 1024 * 1024 + 1);
            Assert.Throws<InvalidDataException>(() => RuleBundleLoader.LoadGzip(path));
            using (var gzip = new GZipStream(File.Create(path), CompressionLevel.Fastest))
            {
                var bytes = new byte[1024 * 1024];
                for (var i = 0; i < 65; i++) gzip.Write(bytes);
            }
            Assert.Throws<InvalidDataException>(() => RuleBundleLoader.LoadGzip(path));
        }
        finally { File.Delete(path); }
    }
}
