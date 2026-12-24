using System.Text;
using System.Text.Json;
using DirTome.Core.Rules;
using DirTome.Core.Storage;
using DirTome.Core.Win32;
using static DirTome.Core.Win32.WindowsPathHelper;

namespace DirTome.Core.Ai;

public enum BatchAiImportStatus { ReadyNew, ReadyOverwrite, SkippedExisting, UnmatchedPath, InvalidItem, SecurityBlocked }

public sealed record BatchAiImportPreviewItem(int? Id, string RawPath, string? TargetNormalizedPath,
    AtlasItemType? TargetItemType, string DisplayName, string Summary, BatchAiImportStatus Status,
    string? ExistingAiSummary, string? Reason, string? TargetRelativePath = null,
    SafetyLight? SuggestedLight = null)
{
    public string DisplayRelativePath => TargetRelativePath ?? RawPath;
}

public sealed record BatchAiImportPreview(string RootNormalizedPath, IReadOnlyList<BatchAiImportPreviewItem> Items,
    int NewCount, int OverwriteCount, int SkippedCount, int UnmatchedCount, int InvalidCount, string? ParseError);

public sealed record BatchAiImportResult(int SavedCount, int OverwrittenCount, int SkippedCount,
    int UnmatchedCount, IReadOnlyList<string> SavedPathKeys);

public sealed class BatchAiImportService
{
    private const string SecretError = "內容包含已儲存的 API 金鑰，已停止匯入。請先移除金鑰。";

    private static bool ContainsSecret(string value, string? secret) =>
        !string.IsNullOrEmpty(secret) && value.Contains(secret, StringComparison.Ordinal);

    public Task<BatchAiImportPreview> PreviewImportAsync(string rootPath, string rawAiResponse,
        FolderTreeExportResult? session, IAiRecordRepository aiRecords, bool overwriteExisting = false,
        string? secretToBlock = null, CancellationToken cancellationToken = default,
        bool allowLightSuggestion = false) => Task.Run(async () =>
    {
        BatchAiImportPreview Error(string message) =>
            new(NormalizePath(rootPath) ?? "", [], 0, 0, 0, 0, 0, message);

        if (ContainsSecret(rawAiResponse, secretToBlock)) return Error(SecretError);
        if (ExtractItems(rawAiResponse) is not { } rows)
            return Error("找不到完整的 JSON 清單。請貼上 AI 回覆的完整內容。");
        var root = FolderTreeExporter.ValidateRoot(rootPath);
        var byId = session != null && root.Equals(session.RootNormalizedPath, StringComparison.OrdinalIgnoreCase)
            ? session.Items.ToDictionary(i => i.Id) : null;
        var byPath = byId?.Values.SelectMany(item => new[] { item.RelativePath, item.RedactedRelativePath }
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(key => (key, item)))
            .ToLookup(pair => pair.key, pair => pair.item, StringComparer.OrdinalIgnoreCase);
        var items = new List<BatchAiImportPreviewItem>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows.EnumerateArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var item = Match(row, root, byId, byPath, allowLightSuggestion);
            if (ContainsSecret(item.Summary, secretToBlock) || ContainsSecret(item.RawPath, secretToBlock))
                return Error(SecretError);
            // Keep only the first valid explanation per target, including aliases by id and by path.
            if (item.TargetNormalizedPath == null || paths.Add(item.TargetNormalizedPath)) items.Add(item);
        }

        if (paths.Count > 0)
        {
            var existing = await aiRecords.GetAiRecordsByPathsAsync(paths);
            for (var i = 0; i < items.Count; i++)
            {
                var item = items[i];
                if (item.TargetNormalizedPath is not { } path || !existing.TryGetValue(PathKey(path), out var record))
                    continue;
                items[i] = item with
                {
                    ExistingAiSummary = record.ResponseText,
                    Status = overwriteExisting ? BatchAiImportStatus.ReadyOverwrite : BatchAiImportStatus.SkippedExisting,
                    Reason = overwriteExisting ? null : "已經有 AI 說明，保留原本的內容。"
                };
            }
        }
        int Count(BatchAiImportStatus status) => items.Count(i => i.Status == status);
        return new BatchAiImportPreview(root, items, Count(BatchAiImportStatus.ReadyNew),
            Count(BatchAiImportStatus.ReadyOverwrite), Count(BatchAiImportStatus.SkippedExisting),
            Count(BatchAiImportStatus.UnmatchedPath),
            Count(BatchAiImportStatus.InvalidItem) + Count(BatchAiImportStatus.SecurityBlocked), null);
    }, cancellationToken);

    private static JsonElement? ExtractItems(string text)
    {
        // Only split Markdown outside a leading JSON value. Summaries may themselves contain backticks.
        var fence = text.IndexOf("```", StringComparison.Ordinal);
        if (fence >= 0)
        {
            if (text.AsSpan(0, fence).IndexOfAny('{', '[') >= 0 && ParseList(text) is { } plain) return plain;
            var blocks = text.Split("```");
            for (var i = 1; i < blocks.Length; i += 2)
                if (ParseList(blocks[i]) is { } list) return list;
        }
        return ParseList(text);
    }

    private static JsonElement? ParseList(string block)
    {
        // Read a single complete envelope without treating trailing prose as JSON.
        var start = block.IndexOfAny(['{', '[']);
        if (start < 0) return null;
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(block[start..]));
            using var document = JsonDocument.ParseValue(ref reader);
            var list = document.RootElement;
            if (list.ValueKind == JsonValueKind.Object && !list.TryGetProperty("items", out list)) return null;
            return list.ValueKind == JsonValueKind.Array ? list.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string Field(JsonElement row, params string[] names)
    {
        if (row.ValueKind == JsonValueKind.Object)
            foreach (var name in names)
                if (row.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    && value.GetString() is { Length: > 0 } text) return text;
        return "";
    }

    private static BatchAiImportPreviewItem Match(JsonElement row, string root,
        IReadOnlyDictionary<int, FolderTreeExportItem>? byId, ILookup<string, FolderTreeExportItem>? byPath,
        bool allowLightSuggestion)
    {
        int? id;
        string raw, summary;
        SafetyLight? light = null;
        try
        {
            id = row.ValueKind == JsonValueKind.Object && row.TryGetProperty("id", out var value)
                && int.TryParse(value.ToString(), out var number) ? number : null;
            raw = Field(row, "path", "relative_path", "rel_path", "name");
            summary = Field(row, "summary", "description", "explanation", "purpose", "note").Trim();
            if (allowLightSuggestion)
                light = AiLightParser.ParseToken(Field(row, "light", "safety_light", "risk"));
        }
        catch (InvalidOperationException) // JsonDocument decodes escaped surrogate pairs on field access.
        {
            return new(null, "", null, null, "", "", BatchAiImportStatus.InvalidItem, null, "這筆內容含有無法辨識的文字。");
        }
        BatchAiImportPreviewItem Reject(BatchAiImportStatus status, string reason) =>
            new(id, raw, null, null, raw, summary, status, null, reason);
        if (summary.Length == 0) return Reject(BatchAiImportStatus.InvalidItem, "缺少用途說明。");
        var original = id.HasValue ? byId?.GetValueOrDefault(id.Value) : null;
        if (original == null && string.IsNullOrWhiteSpace(raw))
            return Reject(BatchAiImportStatus.InvalidItem, "找不到對應的編號或路徑。");

        var trimmedRaw = raw.Trim();
        var relative = trimmedRaw.Replace('\\', '/');
        if (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
        else if (relative.StartsWith('/') && !relative.StartsWith("//", StringComparison.Ordinal))
            relative = relative[1..];
        // Allow a single trailing slash AI models often append to folder paths (e.g. "templates/").
        var hadTrailingSlash = relative.Length > 1 && relative.EndsWith('/') && !relative.EndsWith("//", StringComparison.Ordinal);
        if (hadTrailingSlash) relative = relative[..^1];
        var isRootAlias = relative == "." || (trimmedRaw == "./")
            || (original is { RelativePath: "." } && relative.Equals(DisplayName(root), StringComparison.OrdinalIgnoreCase));
        if (isRootAlias) relative = ".";

        if (trimmedRaw.StartsWith('\\') || relative.StartsWith('/') || relative.Contains(':') || relative.Any(char.IsControl)
            || original == null && relative.Contains("..", StringComparison.Ordinal)
            || !isRootAlias && relative.Split('/').Any(part => part.EndsWith('.') || part.EndsWith(' ')))
            return Reject(BatchAiImportStatus.SecurityBlocked, "路徑不符合資料夾內的相對位置。");

        if (id.HasValue && trimmedRaw.Length > 0 && (original == null ||
            !relative.Equals(original.RelativePath, StringComparison.OrdinalIgnoreCase) &&
            !relative.Equals(original.RedactedRelativePath, StringComparison.OrdinalIgnoreCase)))
            return Reject(BatchAiImportStatus.UnmatchedPath, "編號與路徑對應不一致，為避免寫錯檔案已略過。");
        if (original == null && byPath != null)
        {
            var matches = byPath[relative].Take(2).ToArray();
            if (matches.Length > 1)
                return Reject(BatchAiImportStatus.UnmatchedPath, "這個路徑可能對應多個項目，請提供編號。");
            original = matches.SingleOrDefault();
        }

        var candidate = original?.NormalizedPath ?? (relative == "." ? root : root.TrimEnd('/') + "/" + relative);
        var status = Resolve(root, candidate, out var path, out var type);
        if (status == BatchAiImportStatus.SecurityBlocked)
            return Reject(status, "無法確認位置在這個資料夾內，或路徑經過連結。");
        if (status == BatchAiImportStatus.UnmatchedPath || original != null && original.ItemType != type)
            return Reject(BatchAiImportStatus.UnmatchedPath, "找不到原本的檔案或資料夾。");
        var targetRel = path.Equals(root, StringComparison.OrdinalIgnoreCase)
            ? "." : path[(root.TrimEnd('/').Length + 1)..];
        var folderLight = type == AtlasItemType.Folder ? light : null;
        return new(id, raw, path, type, DisplayName(path), summary, status, null, null, targetRel, folderLight);
    }

    private static BatchAiImportStatus Resolve(string root, string candidate, out string path, out AtlasItemType type)
    {
        path = "";
        type = default;
        var cleanRoot = root.TrimEnd('/');
        var prefix = cleanRoot + "/";
        if (NormalizePath(candidate) is not { } normalized) return BatchAiImportStatus.SecurityBlocked;
        var isRoot = normalized.TrimEnd('/').Equals(cleanRoot, StringComparison.OrdinalIgnoreCase);
        if (!isRoot && (!normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            || normalized.Length == prefix.Length || normalized.AsSpan(prefix.Length).Contains(':')))
            return BatchAiImportStatus.SecurityBlocked;
        if (normalized.Any(char.IsControl)) return BatchAiImportStatus.SecurityBlocked;
        try
        {
            path = NormalizePath(Path.GetFullPath(normalized))!;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return BatchAiImportStatus.SecurityBlocked;
        }
        var resolvedIsRoot = path.TrimEnd('/').Equals(cleanRoot, StringComparison.OrdinalIgnoreCase);
        if (!resolvedIsRoot && (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || path.Length == prefix.Length))
            return BatchAiImportStatus.SecurityBlocked;
        // Read checks every ancestor before reading the leaf's attributes, without opening its contents.
        var info = Win32FileMetadata.Read(path, out var missing);
        if (missing) return BatchAiImportStatus.UnmatchedPath;
        if (info is not { IsReparsePoint: false } metadata) return BatchAiImportStatus.SecurityBlocked;
        if (resolvedIsRoot && !metadata.IsDirectory) return BatchAiImportStatus.SecurityBlocked;
        type = metadata.IsDirectory ? AtlasItemType.Folder : AtlasItemType.File;
        return BatchAiImportStatus.ReadyNew;
    }

    public Task<BatchAiImportResult> CommitImportAsync(BatchAiImportPreview preview, IAiRecordRepository aiRecords,
        AiSourceMode sourceMode, string providerLabel, string modelName, string promptText,
        string? secretToBlock = null, CancellationToken cancellationToken = default) => Task.Run(async () =>
    {
        if (ContainsSecret(promptText, secretToBlock) || ContainsSecret(providerLabel, secretToBlock)
            || ContainsSecret(modelName, secretToBlock) || preview.Items.Any(i => ContainsSecret(i.Summary, secretToBlock)))
            throw new InvalidOperationException(SecretError);
        if (preview.ParseError != null) return new BatchAiImportResult(0, 0, 0, 0, []);
        var ready = preview.Items.Where(i => i.Status is BatchAiImportStatus.ReadyNew or BatchAiImportStatus.ReadyOverwrite)
            .ToArray();
        int skipped = preview.SkippedCount + preview.InvalidCount;
        var entries = new List<AiRecordBatchEntry>();
        if (ready.Length > 0)
        {
            var root = FolderTreeExporter.ValidateRoot(preview.RootNormalizedPath);
            for (int index = 0; index < ready.Length; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = ready[index];
                if (Resolve(root, item.TargetNormalizedPath!, out var path, out var type) != BatchAiImportStatus.ReadyNew
                    || type != item.TargetItemType)
                {
                    skipped++;
                    continue;
                }
                var kind = type == AtlasItemType.File ? "檔案" : "資料夾";
                var context = $"批次資料夾結構說明（第 {index + 1} 筆，{kind}）";
                if (ContainsSecret(context, secretToBlock)) throw new InvalidOperationException(SecretError);
                entries.Add(new(path, type, item.Summary, item.Status == BatchAiImportStatus.ReadyOverwrite, context, item.SuggestedLight));
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (entries.Count == 0) return new BatchAiImportResult(0, 0, skipped, preview.UnmatchedCount, []);
        var saved = await aiRecords.SaveAiRecordsBatchAsync(entries, sourceMode, providerLabel, modelName, "",
            overwriteExisting: true);
        skipped += entries.Count - saved.Count;
        return new BatchAiImportResult(saved.Count, saved.OverwrittenCount, skipped, preview.UnmatchedCount,
            saved.Select(record => record.PathKey).ToArray());
    }, cancellationToken);
}
