using FolderAtlas.Core.Probe;
using FolderAtlas.Core.Rules;
using FolderAtlas.Core.Storage;
using FolderAtlas.Core.Win32;
using static FolderAtlas.Core.Win32.WindowsPathHelper;

namespace FolderAtlas.Core.Services;

public enum BrowseZone { PersonalClutter, SystemSoftware }

public sealed record AtlasItemSnapshot(string NormalizedPath, string DisplayName, AtlasItemType ItemType,
    BrowseZone Zone, FileMetadata? Metadata, MatchEvaluation Evaluation, ProbeHit? ProbeHit,
    NotedItem? Note, bool IsMissing, AiRecord? AiRecord = null)
{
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
        Task.Run<IReadOnlyList<AtlasItemSnapshot>>(async () =>
        {
            var path = NormalizePath(rawPath);
            if (path == null || Win32FileMetadata.Read(path) is not { CanEnter: true })
                throw new IOException("無法進入此資料夾。請確認位置、權限或雲端檔案狀態。");
            var entries = new List<(string Path, FileMetadata Info)>();
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                if (NormalizePath(entry.FullName) is not { } itemPath) continue;
                var attrs = (uint)entry.Attributes;
                if (attrs != uint.MaxValue) entries.Add((itemPath, new(attrs)));
            }
            var notes = await _notes.GetNotesByPathsAsync(entries.Select(e => e.Path));
            var records = _aiRecords == null ? null : await _aiRecords.GetAiRecordsByPathsAsync(entries.Select(e => e.Path));
            var matcher = new RuleMatcher(CurrentRuleBundle.Rules, _folders);
            var items = new List<AtlasItemSnapshot>(entries.Count);
            foreach (var (itemPath, info) in entries)
            {
                token.ThrowIfCancellationRequested();
                items.Add(Snapshot(matcher, itemPath, info.IsDirectory ? AtlasItemType.Folder : AtlasItemType.File,
                    info, notes.GetValueOrDefault(PathKey(itemPath)), false, records?.GetValueOrDefault(PathKey(itemPath))));
            }
            return items.OrderByDescending(x => x.ItemType == AtlasItemType.Folder)
                .ThenBy(x => x.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
        }, token);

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
                    items.Add(Snapshot(matcher, note.NormalizedPath, note.ItemType, metadata, note, missing,
                        records?.GetValueOrDefault(note.PathKey)));
            }
            return items;
        }, token);

    private AtlasItemSnapshot Snapshot(RuleMatcher matcher, string path, AtlasItemType type,
        FileMetadata? metadata, NotedItem? note, bool missing, AiRecord? record)
    {
        var evaluation = type == AtlasItemType.File ? new(path, SafetyLight.White, "FILE_NO_RULE")
            : metadata is null ? new(path, SafetyLight.White, missing ? "MISSING" : "UNAVAILABLE")
            : metadata.Value.IsReparsePoint ? new(path, SafetyLight.White, "REPARSE_SKIPPED", SkippedReason: "reparse_point")
            : matcher.Evaluate(path);
        var probe = evaluation.ReasonCode == "NO_RULE" ? _probe.Lookup(path) : null;
        return new(path, DisplayName(path), type, ClassifyZone(path), metadata, evaluation, probe, note, missing, record);
    }
}
