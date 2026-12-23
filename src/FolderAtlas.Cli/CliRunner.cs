using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using FolderAtlas.Core.Ai;
using FolderAtlas.Core.Probe;
using FolderAtlas.Core.Rules;
using FolderAtlas.Core.Services;
using FolderAtlas.Core.Settings;
using FolderAtlas.Core.Storage;
using FolderAtlas.Core.Win32;

namespace FolderAtlas.Cli;

public sealed class CliRunner(TextWriter stdout, TextWriter stderr, TextReader stdin,
    IReadOnlyDictionary<string, string>? knownFolders = null, LocalProbeService? probe = null)
{
    public const int Success = 0, Failure = 1, UsageError = 2;
    private const int ListTextLimit = 200;

    private const string Help = """
        folderatlas：查詢檔案與資料夾的用途、個人備註與 AI 說明

        用法：folderatlas <指令> [選項]

          inspect <path> [--self] [--limit N]      查看檔案或資料夾；資料夾會列出第一層（預設 200 筆）
          search [query] [--tag T] [--missing] [--limit N]
                                                   搜尋備註與標籤；不給條件就全部列出（預設 100 筆）
          hotspots                                 常用資料夾、規則包狀態、資料庫位置與標籤統計
          note get|clear <path>                    讀取／清空個人備註
          note set <path> [--text S | --stdin] [--tags a,b] [--append] [--type file|folder]
                                                   只更新有給的欄位；--append 接在原備註後
          ai-record get|delete <path>              讀取／移除 AI 說明紀錄（不影響個人備註）
          ai-record save <path> [--text S | --stdin] [--provider P] [--model M] [--prompt S]
                         [--type file|folder]      儲存 AI 說明（不影響個人備註）
          prompt <path> [--json]                   產生去識別化提問，預設輸出純文字

        共用選項（放在指令前後皆可）：
          --db <path>      備註資料庫，預設與桌面版相同
          --rules <path>   規則包 .json.gz，預設與桌面版相同
          --pretty         縮排 JSON
          -h, --help       顯示說明

        沒有值的 JSON 欄位會省略。--type 只在路徑不存在且沒有備註時需要。
        --stdin 讀取 UTF-8；PowerShell 5.1 請先執行 $OutputEncoding = [Text.UTF8Encoding]::new($false)，否則中文會變成 ?。
        結束碼：0 成功、1 執行錯誤、2 參數錯誤。本工具不會刪除、搬移或讀取目標檔案的內容。
        """;

    private static readonly JsonSerializerOptions Compact = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
    private static readonly JsonSerializerOptions Pretty = new(Compact) { WriteIndented = true };

    private readonly IReadOnlyDictionary<string, string> _folders = knownFolders ?? new KnownFoldersResolver().Resolve();

    public async Task<int> RunAsync(IReadOnlyList<string> rawArgs)
    {
        try
        {
            var args = new CliArguments(rawArgs);
            if (args.Has("--help"))
            {
                stdout.WriteLine(Help);
                return Success;
            }
            if (args.Words.Count == 0) throw new UsageException("請指定指令");
            var grouped = args.Words[0] is "note" or "ai-record";
            var operands = args.Words.Skip(grouped ? 2 : 1).ToArray();
            var command = string.Join(' ', args.Words.Take(grouped ? 2 : 1));
            await (command switch
            {
                "inspect" => InspectAsync(args, operands),
                "search" => SearchAsync(args, operands),
                "hotspots" => HotspotsAsync(args, operands),
                "note get" => GetNoteAsync(args, operands),
                "note set" => SetNoteAsync(args, operands),
                "note clear" => ClearNoteAsync(args, operands),
                "ai-record get" => GetAiRecordAsync(args, operands),
                "ai-record save" => SaveAiRecordAsync(args, operands),
                "ai-record delete" => DeleteAiRecordAsync(args, operands),
                "prompt" => PromptAsync(args, operands),
                _ => throw new UsageException($"不認識的指令 {command}")
            });
            return Success;
        }
        catch (UsageException ex)
        {
            stderr.WriteLine($"參數錯誤：{ex.Message}。使用 --help 查看說明。");
            return UsageError;
        }
        catch (CliRuntimeException ex)
        {
            stderr.WriteLine($"執行失敗：{ex.Message}");
            return Failure;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"執行失敗：{UserErrorFormatter.Format(ex)}");
            return Failure;
        }
    }

    private async Task InspectAsync(CliArguments args, string[] operands)
    {
        args.Allow("--self", "--limit");
        var path = PathOperand(operands);
        var limit = args.Limit(200);
        var browser = OpenBrowser(args, OpenNotes(args));
        var target = await FindAsync(browser, path);
        if (args.Has("--self") || target.ItemType == AtlasItemType.File)
        {
            Write(args, Describe(target));
            return;
        }

        var skipped = target.IsMissing ? "missing" : target.IsReparsePoint ? "reparsePoint"
            : target.IsCloudPlaceholder ? "cloudPlaceholder" : target.CanEnter ? null : "unavailable";
        IReadOnlyList<AtlasItemSnapshot> children = [];
        if (skipped == null)
        {
            try { children = await browser.BrowseAsync(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { skipped = "unavailable"; }
        }
        Write(args, skipped != null
            ? new { Target = Describe(target), SkippedReason = skipped }
            : new
            {
                Target = Describe(target),
                Children = children.Take(limit).Select(item => Describe(item, brief: true)),
                TotalCount = children.Count,
                Truncated = children.Count > limit
            });
    }

    private async Task SearchAsync(CliArguments args, string[] operands)
    {
        args.Allow("--tag", "--missing", "--limit");
        var limit = args.Limit(100);
        var items = await OpenBrowser(args, OpenNotes(args))
            .FindNotesAsync(string.Join(' ', operands), args.Get("--tag"), args.Has("--missing"));
        Write(args, new
        {
            Items = items.Take(limit).Select(item => Describe(item, brief: true)),
            TotalCount = items.Count,
            Truncated = items.Count > limit
        });
    }

    private async Task HotspotsAsync(CliArguments args, string[] operands)
    {
        args.Allow();
        if (operands.Length > 0) throw new UsageException("hotspots 不需要其他參數");
        var notes = OpenNotes(args);
        var rules = LoadRules(args);
        Write(args, new
        {
            KnownFolders = _folders,
            Rules = new
            {
                Loaded = rules.IsLoaded, rules.Rules.Count, rules.Revision, rules.SourcePath, Error = rules.ErrorMessage
            },
            Database = notes.DatabasePath,
            Tags = await notes.GetAllTagsWithCountsAsync()
        });
    }

    private async Task GetNoteAsync(CliArguments args, string[] operands)
    {
        args.Allow();
        var path = PathOperand(operands);
        WriteNote(args, path, await OpenNotes(args).GetNoteByPathAsync(path));
    }

    private async Task SetNoteAsync(CliArguments args, string[] operands)
    {
        args.Allow("--text", "--stdin", "--tags", "--append", "--type");
        var path = PathOperand(operands);
        var requested = args.ItemType();
        var text = ReadText(args);
        if (text == null && (args.Has("--append") || !args.Has("--tags")))
            throw new UsageException(args.Has("--append") ? "--append 需要 --text 或 --stdin" : "請提供 --text、--stdin 或 --tags");

        var notes = OpenNotes(args);
        var existing = await notes.GetNoteByPathAsync(path);
        var type = ResolveType(path, existing?.ItemType, requested);
        var original = existing?.NoteText ?? "";
        if (args.Has("--append") && original.Length > 0) text = text!.Length == 0 ? original : original + "\n" + text;
        var tags = args.Get("--tags")?.Split(',', '，') ?? existing?.Tags ?? [];
        WriteNote(args, path, await notes.UpsertNoteAsync(path, type, text ?? original, tags));
    }

    private async Task ClearNoteAsync(CliArguments args, string[] operands)
    {
        args.Allow();
        var path = PathOperand(operands);
        var notes = OpenNotes(args);
        var existing = await notes.GetNoteByPathAsync(path);
        if (existing != null) await notes.UpsertNoteAsync(path, existing.ItemType, "", []);
        Write(args, new { Path = path, Cleared = existing != null });
    }

    private async Task GetAiRecordAsync(CliArguments args, string[] operands)
    {
        args.Allow();
        var path = PathOperand(operands);
        var record = await OpenNotes(args).GetAiRecordByPathAsync(path);
        Write(args, new
        {
            Path = path,
            Found = record != null,
            Source = record?.SourceMode,
            Provider = NullIfEmpty(record?.ProviderLabel),
            Model = NullIfEmpty(record?.ModelName),
            Prompt = NullIfEmpty(record?.PromptText),
            Text = record?.ResponseText,
            record?.UpdatedAt
        });
    }

    private async Task SaveAiRecordAsync(CliArguments args, string[] operands)
    {
        args.Allow("--text", "--stdin", "--provider", "--model", "--prompt", "--type");
        var path = PathOperand(operands);
        var requested = args.ItemType();
        var text = ReadText(args);
        if (string.IsNullOrWhiteSpace(text)) throw new UsageException("請用 --text 或 --stdin 提供 AI 說明");

        var notes = OpenNotes(args);
        var known = (await notes.GetNoteByPathAsync(path))?.ItemType;
        // AI writes never change an existing item's type, so any value works when updating a record.
        if (known == null && await notes.GetAiRecordByPathAsync(path) != null) known = AtlasItemType.File;
        var record = await notes.SaveAiRecordAsync(path, ResolveType(path, known, requested), AiSourceMode.ManualPaste,
            args.Get("--provider") ?? "Agent / CLI", args.Get("--model") ?? "", args.Get("--prompt") ?? "", text);
        Write(args, new
        {
            Path = path, Saved = true, Provider = record.ProviderLabel, Model = NullIfEmpty(record.ModelName), record.UpdatedAt
        });
    }

    private async Task DeleteAiRecordAsync(CliArguments args, string[] operands)
    {
        args.Allow();
        var path = PathOperand(operands);
        var notes = OpenNotes(args);
        var existed = await notes.GetAiRecordByPathAsync(path) != null;
        if (existed) await notes.DeleteAiRecordAsync(path);
        Write(args, new { Path = path, Deleted = existed });
    }

    private async Task PromptAsync(CliArguments args, string[] operands)
    {
        args.Allow("--json");
        var path = PathOperand(operands);
        var item = await FindAsync(OpenBrowser(args, OpenNotes(args)), path);
        var prompt = new DeidentifiedPromptBuilder(_folders).Build(item);
        // The JSON form also leaves out the real path, so either form is safe to pipe onward.
        if (args.Has("--json")) Write(args, new
        {
            Type = item.ItemType,
            Prompt = prompt,
            Notice = "送出前請再確認檔名與子項目名稱是否含其他私人資訊。"
        });
        else stdout.WriteLine(prompt);
    }

    private static SqliteNoteRepository OpenNotes(CliArguments args) => new(args.Get("--db"));

    private static RuleBundleLoadResult LoadRules(CliArguments args) =>
        RuleBundleLoader.LoadDefaultWithInfo(args.Get("--rules") ?? new JsonSettingsStore().Load().CustomRulesFilePath);

    private FolderBrowserService OpenBrowser(CliArguments args, SqliteNoteRepository notes)
    {
        var rules = LoadRules(args);
        if (rules.ErrorMessage != null) stderr.WriteLine($"提醒：{rules.ErrorMessage}");
        return new(notes, _folders, rules.Rules, probe ?? LocalProbeService.FromWindowsRegistry(_folders), notes);
    }

    private static async Task<AtlasItemSnapshot> FindAsync(FolderBrowserService browser, string path)
    {
        if (await browser.InspectAsync(path) is { } item) return item;
        Win32FileMetadata.Read(path, out var missing);
        throw new CliRuntimeException(missing ? $"找不到 {path}" : $"無法讀取 {path}（權限不足，或上層是連結／僅限線上的資料夾）");
    }

    private sealed class CliRuntimeException(string message) : Exception(message);

    private static string PathOperand(string[] operands)
    {
        if (operands.Length != 1) throw new UsageException("請提供一個路徑，含空白時請加引號");
        // PowerShell 5.1 turns "C:\dir\" into a stray quote that can swallow later options, even --db.
        var raw = operands[0].Trim().TrimEnd('"');
        if (raw.Contains('"')) throw new UsageException("路徑含有引號，請去掉路徑結尾的反斜線再試");
        try
        {
            if (raw.Length > 0 && WindowsPathHelper.NormalizePath(Path.GetFullPath(raw)) is { } path) return path;
        }
        catch (ArgumentException) { }
        throw new UsageException("無效或不支援的路徑（只支援本機磁碟機路徑）");
    }

    private static AtlasItemType ResolveType(string path, AtlasItemType? known, AtlasItemType? requested) =>
        Win32FileMetadata.Read(path) is { } info ? info.IsDirectory ? AtlasItemType.Folder : AtlasItemType.File
        : known ?? requested ?? throw new UsageException("路徑不存在或無法讀取，請用 --type file 或 --type folder 指定類型");

    private string? ReadText(CliArguments args)
    {
        if (!args.Has("--stdin")) return args.Get("--text");
        if (args.Has("--text")) throw new UsageException("--text 與 --stdin 只能擇一");
        var text = stdin.ReadToEnd().TrimStart('﻿').TrimEnd('\r', '\n');
        // A failed upstream command must not wipe an existing note.
        return string.IsNullOrWhiteSpace(text) ? throw new UsageException("標準輸入沒有內容") : text;
    }

    private static string? NullIfEmpty(string? value) => string.IsNullOrEmpty(value) ? null : value;

    /// <param name="brief">清單模式：省略規則細節並截短 AI 說明，避免灌爆 Agent 的上下文。</param>
    private static object Describe(AtlasItemSnapshot item, bool brief = false)
    {
        var rule = item.Evaluation.PrimaryRule;
        var ai = item.AiRecord;
        var cut = brief && ai?.ResponseText.Length > ListTextLimit;
        return new
        {
            Path = item.NormalizedPath,
            Name = item.DisplayName,
            Type = item.ItemType,
            item.Zone,
            item.IsReparsePoint,
            item.IsCloudPlaceholder,
            IsMissing = item.IsMissing ? true : (bool?)null,
            item.Evaluation.Light,
            item.Evaluation.ReasonCode,
            Rule = rule == null ? null : new
            {
                rule.Id,
                rule.Text.Name,
                rule.Text.Purpose,
                IfDeleted = brief ? null : rule.Text.IfDeleted,
                Advice = brief ? null : rule.Text.Advice
            },
            Probe = item.ProbeHit,
            item.Evaluation.ParentHint,
            Note = item.Note?.NoteText,
            item.Note?.Tags,
            AiRecord = ai == null ? null : new
            {
                Provider = NullIfEmpty(ai.ProviderLabel),
                Model = NullIfEmpty(ai.ModelName),
                Text = cut ? ai.ResponseText[..ListTextLimit] + "…" : ai.ResponseText,
                TextTruncated = cut ? true : (bool?)null,
                ai.UpdatedAt
            }
        };
    }

    private void WriteNote(CliArguments args, string path, NotedItem? note) => Write(args, new
    {
        Path = path, Found = note != null, Type = note?.ItemType, Note = note?.NoteText, note?.Tags, note?.UpdatedAt
    });

    private void Write(CliArguments args, object value) =>
        stdout.WriteLine(JsonSerializer.Serialize(value, args.Has("--pretty") ? Pretty : Compact));
}
