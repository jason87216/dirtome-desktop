using System.Globalization;
using FolderAtlas.Core.Storage;

namespace FolderAtlas.Cli;

internal sealed class UsageException(string message) : Exception(message);

/// <summary>選項可放在子指令前後；值可寫成「--text 值」或「--text=值」，「--」之後一律視為一般文字。</summary>
internal sealed class CliArguments
{
    private static readonly string[] Global = ["--db", "--rules", "--pretty", "--help"];
    private static readonly HashSet<string> WithValue =
        ["--db", "--rules", "--limit", "--tag", "--tags", "--text", "--type", "--provider", "--model", "--prompt"];
    private static readonly HashSet<string> Flags =
        ["--pretty", "--help", "--self", "--missing", "--stdin", "--append", "--json"];
    private readonly Dictionary<string, string> _options = [];

    public List<string> Words { get; } = [];

    public CliArguments(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (arg == "--")
            {
                Words.AddRange(args.Skip(i + 1));
                break;
            }
            if (arg == "-h") arg = "--help";
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                Words.Add(arg);
                continue;
            }
            var equals = arg.IndexOf('=');
            var name = equals < 0 ? arg : arg[..equals];
            if (Flags.Contains(name) && equals < 0) _options[name] = "";
            else if (!WithValue.Contains(name)) throw new UsageException($"不認識的選項 {arg}");
            else if (equals >= 0) _options[name] = arg[(equals + 1)..];
            // A forgotten value must not silently swallow the next option.
            else if (i + 1 == args.Count || WithValue.Contains(args[i + 1]) || Flags.Contains(args[i + 1]))
                throw new UsageException($"{name} 缺少值");
            else _options[name] = args[++i];
        }
    }

    public bool Has(string name) => _options.ContainsKey(name);
    public string? Get(string name) => _options.GetValueOrDefault(name);

    public void Allow(params string[] names)
    {
        if (_options.Keys.Except(Global).Except(names).FirstOrDefault() is { } extra)
            throw new UsageException($"此指令不支援 {extra}");
    }

    public int Limit(int fallback) => Get("--limit") is not { } raw ? fallback
        : int.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value > 0 ? value
        : throw new UsageException("--limit 必須是正整數");

    public AtlasItemType? ItemType() => Get("--type")?.ToLowerInvariant() switch
    {
        null => null,
        "file" => AtlasItemType.File,
        "folder" => AtlasItemType.Folder,
        _ => throw new UsageException("--type 只能是 file 或 folder")
    };
}
