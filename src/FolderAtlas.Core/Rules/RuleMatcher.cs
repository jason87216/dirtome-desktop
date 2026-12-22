using System.IO.Enumeration;
using static FolderAtlas.Core.Win32.WindowsPathHelper;

namespace FolderAtlas.Core.Rules;

public sealed record MatchEvaluation(string NormalizedPath, SafetyLight Light, string ReasonCode,
    Rule? PrimaryRule = null, string? InheritedFrom = null, string? ParentHint = null, string? SkippedReason = null)
{
    public IReadOnlyList<string> AllMatchedRuleIds { get; init; } = [];
    public IReadOnlyList<string> Conflicts { get; init; } = [];
}

public sealed class RuleMatcher
{
    private readonly IFileSystemView _fs;
    private readonly IReadOnlySet<string> _hardRoots;
    private readonly List<(Rule Rule, Pattern[] Includes, Pattern[] Excludes)> _compiled = [];

    private sealed record Candidate(Rule Rule, DeriveResult Result, Pattern Pattern);

    private sealed record Pattern(bool Anchored, string[] Parts, int Wildcards)
    {
        public (bool Anchored, int LiteralCount, int NegativeWildcardCount) Specificity =>
            (Anchored, Parts.Length - Wildcards, -Wildcards);

        public bool Matches(string[] target)
        {
            var offset = target.Length - Parts.Length;
            if (offset < 0 || Anchored && offset != 0) return false;
            for (var i = 0; i < Parts.Length; i++)
                if (!FileSystemName.MatchesSimpleExpression(Parts[i], target[offset + i], ignoreCase: true))
                    return false;
            return true;
        }
    }

    private static string[] Split(string path) => path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);

    public RuleMatcher(IEnumerable<Rule> rules, IReadOnlyDictionary<string, string> knownFolders, IFileSystemView? fs = null)
    {
        _fs = fs ?? new RealFileSystemView();
        _hardRoots = BuildHardProtectedRoots(knownFolders);
        foreach (var rule in rules)
        {
            var includes = Compile(rule.Match.Paths).ToArray();
            if (includes.Length > 0) _compiled.Add((rule, includes, Compile(rule.Match.ExcludePaths).ToArray()));
        }

        IEnumerable<Pattern> Compile(IEnumerable<string> patterns)
        {
            foreach (var pattern in patterns)
            {
                var parts = Split(pattern);
                if (parts.Length == 0) continue;
                var anchored = parts[0] != "**";
                if (!anchored) parts = parts[1..];
                else if (parts[0].StartsWith('{') && parts[0].EndsWith('}'))
                {
                    if (!knownFolders.TryGetValue(parts[0][1..^1], out var root)) continue;
                    parts = [.. Split(root), .. parts[1..]];
                }
                if (parts.Length > 0)
                    yield return new(anchored, parts, parts.Count(p => p.Contains('*') || p.Contains('?')));
            }
        }
    }

    private bool? Contains(string? path, IReadOnlyList<string> names)
    {
        if (names.Count == 0) return true;
        if (path is null) return false;
        var children = _fs.ListChildNames(path);
        return children is null ? null : names.All(children.Contains);
    }

    private List<Candidate> Direct(string path)
    {
        var segments = Split(path);
        var parent = ParentOf(path);
        var candidates = new List<Candidate>();
        foreach (var (rule, includes, excludes) in _compiled)
        {
            Pattern? best = null;
            foreach (var pattern in includes)
                if (pattern.Matches(segments) && (best is null || pattern.Specificity.CompareTo(best.Specificity) > 0))
                    best = pattern;
            if (best is null || excludes.Any(pattern => pattern.Matches(segments))) continue;
            if (rule.DisabledFailClosed)
            {
                candidates.Add(new(rule, new(SafetyLight.White, "FAIL_CLOSED_RULE"), best));
                continue;
            }
            var satisfied = Contains(parent, rule.Match.ParentContains) & Contains(path, rule.Match.SelfContains);
            if (satisfied == false) continue;
            var result = satisfied is null ? new DeriveResult(SafetyLight.White, "CONDITION_UNREADABLE")
                : SafetyLightDeriver.DeriveLight(rule.Facts);
            candidates.Add(new(rule, result, best));
        }
        return candidates;
    }

    private static Candidate Best(IEnumerable<Candidate> candidates, bool ignoreLight = false) =>
        candidates.OrderByDescending(c => ignoreLight ? 0 : (int)c.Result.Light)
            .ThenByDescending(c => c.Pattern.Specificity).ThenBy(c => c.Rule.Id, StringComparer.Ordinal).First();

    public MatchEvaluation Evaluate(string rawPath)
    {
        var path = NormalizePath(rawPath);
        if (path is null) return new(rawPath, SafetyLight.White, "INVALID_PATH", SkippedReason: "invalid_path");
        if (_fs.IsReparse(path)) return new(path, SafetyLight.White, "REPARSE_SKIPPED", SkippedReason: "reparse_point");

        var direct = Direct(path);
        var allIds = direct.Select(c => c.Rule.Id).ToArray();
        if (IsHardProtected(path, _hardRoots))
            return new(path, SafetyLight.Red, "HARD_PROTECTED", direct.Count == 0 ? null : Best(direct, true).Rule)
            {
                AllMatchedRuleIds = allIds
            };

        Candidate? winner = direct.Count > 0 ? Best(direct) : null;
        string[] conflicts = winner != null && direct.Any(c => c.Result.Light != winner.Result.Light)
            ? direct.Select(c => $"{c.Rule.Id}({c.Result.Light.ToString().ToLowerInvariant()})").ToArray()
            : [];

        if (winner is null || winner.Result.Light != SafetyLight.Red)
        {
            string? hint = null;
            for (var parent = ParentOf(path); parent != null; parent = ParentOf(parent))
            {
                var candidates = Direct(parent);
                if (candidates.Count == 0) continue;
                var reds = candidates.Where(c => c.Result.Light == SafetyLight.Red && c.Rule.AppliesTo == "subtree").ToList();
                if (reds.Count > 0)
                {
                    var rule = Best(reds).Rule;
                    return new(path, SafetyLight.Red, "INHERITED_RED_SUBTREE", rule, rule.Id)
                    {
                        AllMatchedRuleIds = allIds,
                        Conflicts = conflicts
                    };
                }
                if (winner != null || hint != null) continue;
                var best = Best(candidates);
                var name = best.Rule.Text.Name.Length == 0 ? best.Rule.Id : best.Rule.Text.Name;
                hint = best.Result.Light == SafetyLight.Green
                    ? $"請整包處理上層：{name}（{best.Rule.Id}）"
                    : $"位於 {name}（{best.Result.Light.ToString().ToLowerInvariant()}）內，本層無直接規則";
            }
            if (winner is null)
                return new(path, SafetyLight.White, "NO_RULE", ParentHint: hint);
        }

        return new(path, winner.Result.Light, winner.Result.ReasonCode, winner.Rule)
        {
            AllMatchedRuleIds = allIds,
            Conflicts = conflicts
        };
    }
}
