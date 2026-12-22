using FolderAtlas.Core.Probe;
using FolderAtlas.Core.Rules;
using FolderAtlas.Core.Storage;
using FolderAtlas.Core.Win32;
using static FolderAtlas.Core.Win32.WindowsPathHelper;

namespace FolderAtlas.Core.Services;

public enum BrowseZone { PersonalClutter, SystemSoftware }

public sealed record AtlasItemSnapshot(string NormalizedPath, string DisplayName, AtlasItemType ItemType,
    BrowseZone Zone, FileMetadata? Metadata, MatchEvaluation Evaluation, ProbeHit? ProbeHit,
    NotedItem? Note, bool IsMissing, AiRecord? AiRecord = null,
    DateTimeOffset? LastModifiedUtc = null, long? FileSizeBytes = null)
{
    public bool IsHidden => Metadata?.IsHidden == true;
    public bool IsReparsePoint => Metadata?.IsReparsePoint == true;
    public bool IsCloudPlaceholder => Metadata?.IsCloudPlaceholder == true;
    public bool CanEnter => ItemType == AtlasItemType.Folder && Metadata?.CanEnter == true && !IsMissing;
}

public sealed class FolderBrowserService
{
    private readonly INoteRepository _notes;
    private readonly IReadOnlyDictionary<string, string> _folders;
    private readonly IAiRecordRepository? _aiRecords;
    public RuleBundleLoadResult CurrentRuleBundle { get; private set; }
    public void ReloadRules(RuleBundleLoadResult bundle) => CurrentRuleBundle = bundle;
    private readonly LocalProbeService _probe;
    private readonly List<string> _systemRoots = [];

    public FolderBrowserService(INoteRepository notes, IReadOnlyDictionary<string, string> folders,
        IReadOnlyList<Rule> rules, LocalProbeService probe, IAiRecordRepository? aiRecords = null)
    {
        (_notes, _folders, _probe) = (notes, folders, probe);
        _aiRecords = aiRecords ?? notes as IAiRecordRepository;
        CurrentRuleBundle = new(rules, null, null, rules.Count > 0, null);
        foreach (var name in new[] { "LocalAppData", "LocalAppDataLow", "RoamingAppData", "ProgramData",
            "ProgramFiles", "ProgramFilesX86", "Windows", "Temp" })
            if (folders.TryGetValue(name, out var path) && NormalizePath(path) is { } root)
                _systemRoots.Add(root);
        if (folders.TryGetValue("UserProfile", out var profile)) _systemRoots.Add(NormalizePath(profile) + "/AppData");
    }

    public BrowseZone ClassifyZone(string rawPath)
    {
        var path = NormalizePath(rawPath) ?? "";
        return _systemRoots.Any(root => path.Equals(root, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase))
            ? BrowseZone.SystemSoftware : BrowseZone.PersonalClutter;
    }

    public Task<IReadOnlyList<AtlasItemSnapshot>> BrowseAsync(string rawPath, CancellationToken token = default) =>
        BrowseAsync(rawPath, includeHidden: true, token);

    public Task<IReadOnlyList<AtlasItemSnapshot>> BrowseAsync(string rawPath, bool includeHidden, CancellationToken token = default) =>
        Task.Run<IReadOnlyList<AtlasItemSnapshot>>(async () =>
        {
            var path = NormalizePath(rawPath);
            if (path == null || Win32FileMetadata.Read(path) is not { CanEnter: true })
                throw new IOException("無法進入此資料夾。請確認位置、權限或雲端檔案狀態。");
            var entries = new List<(string Path, FileMetadata Info, DateTimeOffset? ModifiedUtc, long? FileSize)>();
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (NormalizePath(entry.FullName) is not { } itemPath) continue;
                var attrs = (uint)entry.Attributes;
                if (attrs == uint.MaxValue) continue;
                var info = new FileMetadata(attrs);
                if (!includeHidden && info.IsHidden) continue;
                var (modified, size) = ReadEntryStats(entry, info);
                entries.Add((itemPath, info, modified, size));
            }
            var notes = await _notes.GetNotesByPathsAsync(entries.Select(e => e.Path));
            var records = _aiRecords == null ? null : await _aiRecords.GetAiRecordsByPathsAsync(entries.Select(e => e.Path));
            var matcher = new RuleMatcher(CurrentRuleBundle.Rules, _folders);
            var items = new List<AtlasItemSnapshot>(entries.Count);
            foreach (var (itemPath, info, modified, size) in entries)
            {
                token.ThrowIfCancellationRequested();
                items.Add(Snapshot(matcher, itemPath, info.IsDirectory ? AtlasItemType.Folder : AtlasItemType.File,
                    info, notes.GetValueOrDefault(PathKey(itemPath)), false, records?.GetValueOrDefault(PathKey(itemPath)),
                    modified, size));
            }
            return items.OrderByDescending(x => x.ItemType == AtlasItemType.Folder)
                .ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }, token);

    /// <summary>Inspects one item without listing it. Null when it is unreadable and has no saved note.</summary>
    public Task<AtlasItemSnapshot?> InspectAsync(string rawPath) => Task.Run(async () =>
    {
        if (NormalizePath(rawPath) is not { } path) return null;
        var metadata = Win32FileMetadata.Read(path, out var missing);
        var note = await _notes.GetNoteByPathAsync(path);
        AtlasItemType? type = metadata is { } info ? info.IsDirectory ? AtlasItemType.Folder : AtlasItemType.File : note?.ItemType;
        if (type == null) return null;
        var record = _aiRecords == null ? null : await _aiRecords.GetAiRecordByPathAsync(path);
        var (modified, size) = ReadPathStats(path, type.Value, metadata);
        return Snapshot(new(CurrentRuleBundle.Rules, _folders), path, type.Value, metadata, note, missing, record, modified, size);
    });

    public Task<IReadOnlyList<AtlasItemSnapshot>> FindNotesAsync(string? query, string? tag,
        bool missingOnly = false, CancellationToken token = default) =>
        Task.Run<IReadOnlyList<AtlasItemSnapshot>>(async () =>
        {
            var notes = await _notes.SearchNotesAsync(query, tag);
            var records = _aiRecords == null ? null : await _aiRecords.GetAiRecordsByPathsAsync(notes.Select(n => n.NormalizedPath));
            var matcher = new RuleMatcher(CurrentRuleBundle.Rules, _folders);
            var items = new List<AtlasItemSnapshot>();
            foreach (var note in notes)
            {
                token.ThrowIfCancellationRequested();
                var metadata = Win32FileMetadata.Read(note.NormalizedPath, out var missing);
                if (metadata is { } info && info.IsDirectory != (note.ItemType == AtlasItemType.Folder))
                {
                    metadata = null;
                    missing = true;
                }
                if (!missingOnly || missing)
                {
                    var (modified, size) = ReadPathStats(note.NormalizedPath, note.ItemType, metadata);
                    items.Add(Snapshot(matcher, note.NormalizedPath, note.ItemType, metadata, note, missing,
                        records?.GetValueOrDefault(note.PathKey), modified, size));
                }
            }
            return items;
        }, token);

    private static (DateTimeOffset? ModifiedUtc, long? FileSize) ReadEntryStats(FileSystemInfo entry, FileMetadata info)
    {
        try
        {
            DateTimeOffset? modified = entry.LastWriteTimeUtc > DateTime.MinValue
                ? new DateTimeOffset(DateTime.SpecifyKind(entry.LastWriteTimeUtc, DateTimeKind.Utc))
                : null;
            // Read Length directly from FileSystemInfo's WIN32_FIND_DATA (never opens files or recurses into folders).
            long? size = !info.IsDirectory && !info.IsReparsePoint && entry is FileInfo file ? file.Length : null;
            return (modified, size);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
            return (null, null);
        }
    }

    private static (DateTimeOffset? ModifiedUtc, long? FileSize) ReadPathStats(string path, AtlasItemType type, FileMetadata? metadata)
    {
        if (metadata is not { IsReparsePoint: false } info) return (null, null);
        try
        {
            FileSystemInfo entry = type == AtlasItemType.Folder ? new DirectoryInfo(path) : new FileInfo(path);
            return ReadEntryStats(entry, info);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, null);
        }
    }

    private AtlasItemSnapshot Snapshot(RuleMatcher matcher, string path, AtlasItemType type,
        FileMetadata? metadata, NotedItem? note, bool missing, AiRecord? record,
        DateTimeOffset? modifiedUtc = null, long? fileSizeBytes = null)
    {
        var evaluation = type == AtlasItemType.File ? new(path, SafetyLight.White, "FILE_NO_RULE")
            : metadata is null ? new(path, SafetyLight.White, missing ? "MISSING" : "UNAVAILABLE")
            : metadata.Value.IsReparsePoint ? new(path, SafetyLight.White, "REPARSE_SKIPPED", SkippedReason: "reparse_point")
            : matcher.Evaluate(path);
        var probe = evaluation.ReasonCode == "NO_RULE" ? _probe.Lookup(path) : null;
        return new(path, DisplayName(path), type, ClassifyZone(path), metadata, evaluation, probe, note, missing,
            record, modifiedUtc, fileSizeBytes);
    }
}
