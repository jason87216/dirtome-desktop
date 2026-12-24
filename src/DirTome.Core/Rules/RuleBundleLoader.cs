using System.Buffers.Binary;
using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using DirTome.Core.Win32;

namespace DirTome.Core.Rules;

public sealed record MatchSpec(IReadOnlyList<string> Paths, IReadOnlyList<string> ExcludePaths,
    IReadOnlyList<string> ParentContains, IReadOnlyList<string> SelfContains);

public sealed record RuleText(string Name, string Purpose, string IfDeleted, string Advice, string Locale);

public sealed record Rule(string Id, string AppliesTo, MatchSpec Match, bool StopDescend, Facts Facts,
    RuleText Text, IReadOnlyList<string> Sources, string ContentHash, bool DisabledFailClosed);

public sealed record RuleBundleLoadResult(IReadOnlyList<Rule> Rules, string? SourcePath,
    int? Revision, bool IsLoaded, string? ErrorMessage);

public static class RuleBundleLoader
{
    public const string FileName = "rules.windows.zh-TW.v1.json.gz";
    private const int MaxCompressed = 8 * 1024 * 1024, MaxRaw = 64 * 1024 * 1024;

    public static IReadOnlyList<Rule> LoadDefault() => LoadDefaultWithInfo().Rules;

    public static RuleBundleLoadResult LoadDefaultWithInfo(string? customPath = null)
    {
        string? warning = null;
        if (!string.IsNullOrWhiteSpace(customPath))
        {
            if (TryLoad(customPath) is { } custom) return custom;
            warning = "找不到自訂規則檔，已改找預設規則。";
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var paths = new List<string>();
        if (Path.IsPathFullyQualified(local)) paths.Add(Path.Combine(local, "DirTome", "rules", FileName));
        paths.Add(Path.Combine(AppContext.BaseDirectory, "rules", FileName));
#if DEBUG
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            if (!File.Exists(Path.Combine(dir.FullName, "DirTome.sln"))) continue;
            paths.Add(Path.Combine(dir.FullName, "..", "dirtome", "dist", FileName));
            paths.Add(Path.Combine(dir.FullName, "..", "folderatlas-rules", "dist", FileName));
            break;
        }
#endif
        RuleBundleLoadResult? failure = null;
        foreach (var path in paths)
        {
            var result = TryLoad(path);
            if (result == null) continue;
            if (result.IsLoaded) return result with { ErrorMessage = warning ?? failure?.ErrorMessage };
            failure ??= result;
        }
        return failure ?? new([], customPath, null, false, warning + "找不到預設規則檔。");
    }

    // Only a missing file permits falling back from a custom source.
    private static RuleBundleLoadResult? TryLoad(string path)
    {
        try
        {
            path = Path.GetFullPath(path);
            var info = Win32FileMetadata.Read(path, out var missing);
            if (missing) return null;
            if (info is not { IsReparsePoint: false, IsCloudPlaceholder: false, IsDirectory: false })
                return new([], path, null, false, "請選擇可讀取的本機規則檔，避開連結和僅限線上的檔案。");
            return ReadGzip(path);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            return new([], path, null, false, $"無法載入規則檔「{Path.GetFileName(path)}」，請確認檔案格式與讀取權限。");
        }
    }

    public static IReadOnlyList<Rule> LoadGzip(string path) => ReadGzip(path).Rules;

    private static RuleBundleLoadResult ReadGzip(string path)
    {
        var full = Path.GetFullPath(path);
        Win32FileMetadata.EnsureNoReparseOrCloud(full);
        using var input = File.OpenRead(full);
        return ReadGzip(input, path);
    }

    internal static RuleBundleLoadResult ReadGzip(Stream input, string path)
    {
        if (input.Length is < 18 or > MaxCompressed) throw new InvalidDataException("規則包大小不符。");
        Span<byte> trailer = stackalloc byte[4];
        input.Seek(-4, SeekOrigin.End);
        input.ReadExactly(trailer);
        input.Position = 0;
        using var gzip = new GZipStream(input, CompressionMode.Decompress, leaveOpen: true);
        using var output = new MemoryStream();
        var buffer = new byte[65536];
        int read;
        while ((read = gzip.Read(buffer)) > 0)
        {
            if (output.Length + read > MaxRaw) throw new InvalidDataException("規則包解壓後超過上限。");
            output.Write(buffer, 0, read);
        }
        if (output.Length != BinaryPrimitives.ReadUInt32LittleEndian(trailer))
            throw new InvalidDataException("規則包不完整。");
        output.Position = 0;
        using var document = JsonDocument.Parse(output);
        var rules = Load(document.RootElement);
        var revision = Get(document.RootElement, "revision");
        return new(rules, path, revision.ValueKind == JsonValueKind.Number && revision.TryGetInt32(out var number)
            ? number : null, true, null);
    }

    public static IReadOnlyList<Rule> Load(string json)
    {
        using var document = JsonDocument.Parse(json);
        return Load(document.RootElement);
    }

    public static IReadOnlyList<Rule> Load(JsonElement bundle)
    {
        var schema = Get(bundle, "schema");
        var rules = Get(bundle, "rules");
        if (schema.ValueKind != JsonValueKind.Number || !schema.TryGetInt32(out var version) || version != 1
            || Get(bundle, "platform").ValueKind != JsonValueKind.Undefined && Str(bundle, "platform") != "windows"
            || rules.ValueKind != JsonValueKind.Array || Duplicate(bundle, "rules"))
            throw new InvalidDataException("不支援的規則包格式。");
        return rules.EnumerateArray().Select(r => ParseRule(r, Str(bundle, "locale"))).ToArray();
    }

    private static Rule ParseRule(JsonElement raw, string locale)
    {
        var match = Get(raw, "match");
        if (!Strings(match, "paths", out var paths) || paths.Length == 0 || !paths.All(ValidPattern)
            || Duplicate(raw, "match") || Duplicate(match, "paths"))
            throw new InvalidDataException("無法判讀規則的比對路徑。");

        var id = Str(raw, "id");
        var applies = Get(raw, "applies_to").ValueKind == JsonValueKind.Undefined ? "self" : Str(raw, "applies_to");
        var stop = Get(raw, "stop_descend").ValueKind;
        var f = Get(raw, "facts");
        var facts = new Facts(Str(f, "required_by"), Str(f, "user_data"), Str(f, "recovery"));
        var valid = KnownKeys(raw, "id", "applies_to", "match", "stop_descend", "facts", "text", "sources", "content_hash")
            && KnownKeys(match, "paths", "exclude_paths", "parent_contains", "self_contains")
            && KnownKeys(f, "required_by", "user_data", "recovery")
            && Regex.IsMatch(id, @"^[a-z0-9-]+(\.[a-z0-9-]+)+\z", RegexOptions.NonBacktracking)
            && stop is JsonValueKind.True or JsonValueKind.False or JsonValueKind.Undefined
            && facts.IsValid && facts is not { UserData: "true", Recovery: "automatic" }
            && (applies == "self" || applies == "subtree" && SafetyLightDeriver.DeriveLight(facts).Light == SafetyLight.Red);
        valid &= Strings(match, "exclude_paths", out var excluded) && excluded.All(ValidPattern);
        valid &= Strings(match, "parent_contains", out var parent);
        valid &= Strings(match, "self_contains", out var self);
        var t = Get(raw, "text");
        var text = new RuleText(Str(t, "name"), Str(t, "purpose"), Str(t, "if_deleted"), Str(t, "advice"),
            Str(t, "locale") is { Length: > 0 } lang ? lang : locale);
        var sources = Get(raw, "sources");
        string[] links = sources.ValueKind != JsonValueKind.Array ? [] : sources.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!)
            .Where(url => Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps).ToArray();
        if (!valid)
            return new(id, "self", new(paths, excluded.Where(ValidPattern).ToArray(), [], []), false,
                new("unknown", "unknown", "unknown"), text, links, "", true);
        return new(id, applies, new(paths, excluded, parent, self), stop == JsonValueKind.True,
            facts, text, links, Str(raw, "content_hash"), false);
    }

    private static JsonElement Get(JsonElement obj, string key) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(key, out var value) ? value : default;

    private static string Str(JsonElement obj, string key) =>
        Get(obj, key) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";

    private static bool Duplicate(JsonElement obj, string key) =>
        obj.EnumerateObject().Count(p => p.NameEquals(key)) > 1;

    private static bool KnownKeys(JsonElement obj, params string[] allowed)
    {
        var seen = new HashSet<string>();
        return obj.ValueKind == JsonValueKind.Object && obj.EnumerateObject().All(p =>
            allowed.Contains(p.Name) && seen.Add(p.Name));
    }

    private static bool Strings(JsonElement obj, string key, out string[] values)
    {
        var array = Get(obj, key);
        values = [];
        if (array.ValueKind == JsonValueKind.Undefined) return true;
        if (array.ValueKind != JsonValueKind.Array || array.EnumerateArray().Any(x =>
            x.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(x.GetString()))) return false;
        values = array.EnumerateArray().Select(x => x.GetString()!).ToArray();
        return true;
    }

    private static bool ValidPattern(string path)
    {
        var norm = path.Replace('\\', '/');
        var parts = norm.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (norm.StartsWith("//", StringComparison.Ordinal) || parts.Length == 0) return false;
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            if (part == ".." || part.Contains("**") && (i != 0 || part != "**" || parts.Length == 1)) return false;
            foreach (Match token in Regex.Matches(part, @"\{([A-Za-z0-9_]+)\}"))
            {
                var name = token.Groups[1].Value;
                if (i != 0 || token.Value != part || name is not ("Temp" or "SystemDrive") && !KnownFoldersResolver.Ids.ContainsKey(name))
                    return false;
            }
        }
        return true;
    }
}
