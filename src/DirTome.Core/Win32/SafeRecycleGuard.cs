using DirTome.Core.Rules;
using DirTome.Core.Services;
using DirTome.Core.Storage;
using static DirTome.Core.Win32.WindowsPathHelper;

namespace DirTome.Core.Win32;

public enum DriveRecycleSupport { Unavailable, Fixed, NonRecyclable }
public enum RecycleBlockReason { None, InvalidPath, Missing, HardProtectedRoot, ReparsePoint, NonRecyclableDrive, Unavailable, IdentityMismatch }

public sealed record RecyclePreflightResult(bool CanRecycle, RecycleBlockReason BlockReason, string? BlockMessage,
    string? NormalizedPath, string DisplayName, AtlasItemType ItemType, SafetyLight SafetyLight,
    string? RuleName, string? IfDeleted, bool IsProgramBody, bool IsCloudSynced, bool HasUserNote,
    string UserNoteText, IReadOnlyList<string> UserTags, FolderIdentity? TargetIdentity = null)
{
    public bool IsRedWarning => SafetyLight == SafetyLight.Red;
}

public sealed class SafeRecycleGuard
{
    private readonly HashSet<string> _protected;
    private readonly Func<string, DriveRecycleSupport> _checkDrive;
    private readonly HashSet<string> _dataRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, FolderIdentity?> _identityProvider;
    private readonly string? _profile;
    private readonly string?[] _programRoots;
    private readonly string?[] _cloudRoots;

    public SafeRecycleGuard(IReadOnlyDictionary<string, string> knownFolders,
        Func<string, DriveRecycleSupport> checkDrive, IEnumerable<string>? cloudRoots = null,
        Func<string, FolderIdentity?>? identityProvider = null, IEnumerable<string>? additionalProtectedRoots = null)
    {
        _checkDrive = checkDrive;
        _identityProvider = identityProvider ?? Win32FileMetadata.TryGetItemIdentity;
        _protected = BuildHardProtectedRoots(knownFolders);
        string? Root(string key) => NormalizePath(knownFolders.GetValueOrDefault(key));
        foreach (var key in new[] { "LocalAppData", "RoamingAppData" })
            if (Root(key) is { } root) _protected.Add(root);
        if (Root("LocalAppData") is { } local) _dataRoots.Add(local + "/DirTome");
        if (NormalizePath(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) is { } actual)
            _dataRoots.Add(actual + "/DirTome");
        foreach (var raw in additionalProtectedRoots ?? [])
            if (NormalizePath(raw) is { } data) _dataRoots.Add(data);
        _protected.UnionWith(_dataRoots);
        _profile = Root("UserProfile");
        _programRoots = [Root("ProgramFiles"), Root("ProgramFilesX86")];
        _cloudRoots = cloudRoots?.Select(NormalizePath).ToArray() ??
            new[] { "OneDrive", "OneDriveConsumer", "OneDriveCommercial" }.Select(
                name => NormalizePath(Environment.GetEnvironmentVariable(name))).ToArray();
    }

    private static bool Within(string path, string? root) => root != null &&
        (path.Equals(root, StringComparison.OrdinalIgnoreCase) ||
         path.StartsWith(root.TrimEnd('/') + "/", StringComparison.OrdinalIgnoreCase));

    private bool IsSynced(string path)
    {
        if (_cloudRoots.Any(root => Within(path, root))) return true;
        if (_profile == null || !Within(path, _profile) || path.Length <= _profile.Length) return false;
        var folder = path[(_profile.Length + 1)..].Split('/', 2)[0];
        return folder.StartsWith("OneDrive", StringComparison.OrdinalIgnoreCase)
            || folder.Equals("Dropbox", StringComparison.OrdinalIgnoreCase)
            || folder.Equals("Google Drive", StringComparison.OrdinalIgnoreCase)
            || folder.Equals("iCloudDrive", StringComparison.OrdinalIgnoreCase)
            || folder.Equals("iCloud Drive", StringComparison.OrdinalIgnoreCase);
    }

    // The general path normalizer also accepts drive-relative paths and trims spaces.
    // Reject inputs that Shell could resolve to a different item.
    internal static string? NormalizeTarget(string raw)
    {
        if (raw is not [_, ':', '/' or '\\', ..] || !char.IsAsciiLetter(raw[0])) return null;
        foreach (var part in raw[3..].Split('/', '\\'))
            if (part.EndsWith('.') || part.EndsWith(' ') ||
                part.Any(c => c < ' ' || c is ':' or '"' or '<' or '>' or '|' or '*' or '?')) return null;
        return raw == raw.TrimEnd() ? NormalizePath(raw) : null;
    }

    internal bool IsProtected(string path) => IsHardProtected(path, _protected) || _dataRoots.Any(root => Within(path, root));

    internal static bool IsNetworkShare(string raw) =>
        raw is ['/' or '\\', '/' or '\\', not ('?' or '.'), ..];

    public RecyclePreflightResult Evaluate(AtlasItemSnapshot snapshot)
    {
        var path = NormalizeTarget(snapshot.NormalizedPath);
        var rule = snapshot.Evaluation.PrimaryRule;
        var reason = snapshot switch
        {
            _ when IsNetworkShare(snapshot.NormalizedPath) => RecycleBlockReason.NonRecyclableDrive,
            _ when path == null => RecycleBlockReason.InvalidPath,
            _ when IsProtected(path) => RecycleBlockReason.HardProtectedRoot,
            { IsMissing: true } => RecycleBlockReason.Missing,
            { IsReparsePoint: true } => RecycleBlockReason.ReparsePoint,
            { IsCloudPlaceholder: true } or { Metadata: null } => RecycleBlockReason.Unavailable,
            _ when !Enum.IsDefined(snapshot.ItemType) ||
                snapshot.Metadata.Value.IsDirectory != (snapshot.ItemType == AtlasItemType.Folder)
                => RecycleBlockReason.Unavailable,
            _ => _checkDrive(path) switch
            {
                DriveRecycleSupport.Fixed => RecycleBlockReason.None,
                DriveRecycleSupport.NonRecyclable => RecycleBlockReason.NonRecyclableDrive,
                _ => RecycleBlockReason.Unavailable
            }
        };
        return new(reason == RecycleBlockReason.None, reason, BlockMessage(reason), path, snapshot.DisplayName,
            snapshot.ItemType, snapshot.Evaluation.Light, rule?.Text.Name, rule?.Text.IfDeleted,
            rule?.Facts.RequiredBy == "program" || path != null && _programRoots.Any(root => Within(path, root)),
            snapshot.IsCloudPlaceholder || path != null && IsSynced(path),
            snapshot.Note != null, snapshot.Note?.NoteText ?? "", snapshot.Note?.Tags ?? [],
            reason == RecycleBlockReason.None ? _identityProvider(path!) : null);
    }

    internal static string? BlockMessage(RecycleBlockReason reason) => reason switch
    {
        RecycleBlockReason.None => null,
        RecycleBlockReason.InvalidPath => "這個位置無法使用。",
        RecycleBlockReason.IdentityMismatch => "這個項目在確認後已被更動或替換，已停止操作，請重新整理後再試。",
        RecycleBlockReason.Missing => "找不到這個項目，請重新整理。",
        RecycleBlockReason.HardProtectedRoot => "這是重要的系統或個人資料夾，不能移至資源回收筒。",
        RecycleBlockReason.ReparsePoint => "為了保護連結指向的資料，無法在這裡移除連結。",
        RecycleBlockReason.NonRecyclableDrive => "這個磁碟不支援資源回收筒，已停止操作",
        _ => "無法確認這個項目的狀態，已停止操作。"
    };
}
