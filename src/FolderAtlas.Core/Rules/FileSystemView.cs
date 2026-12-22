using FolderAtlas.Core.Win32;
using static FolderAtlas.Core.Win32.WindowsPathHelper;

namespace FolderAtlas.Core.Rules;

public interface IFileSystemView
{
    // null means unreadable. An empty set is a successful read.
    IReadOnlySet<string>? ListChildNames(string path);
    bool IsReparse(string path);
    bool IsCloudOnly(string path);
}

public sealed class RealFileSystemView : IFileSystemView
{
    // A view belongs to a single refresh. Never reuse a previous scan's conditions.
    private readonly Dictionary<string, IReadOnlySet<string>?> _cache = new(StringComparer.OrdinalIgnoreCase);

    public bool IsReparse(string path) => Win32FileMetadata.IsReparsePoint(path);
    public bool IsCloudOnly(string path) => Win32FileMetadata.IsCloudPlaceholder(path);

    public IReadOnlySet<string>? ListChildNames(string path)
    {
        if (_cache.TryGetValue(path, out var names)) return names;
        try
        {
            if (Win32FileMetadata.Read(path) is { CanEnter: true })
                names = Directory.EnumerateFileSystemEntries(path).Select(p => Path.GetFileName(p))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { names = null; }
        return _cache[path] = names;
    }
}

public sealed class MemoryFileSystemView : IFileSystemView
{
    private readonly Dictionary<string, HashSet<string>> _children;
    private readonly HashSet<string> _unreadable, _reparse, _cloud;

    public MemoryFileSystemView(IReadOnlyDictionary<string, string[]>? children = null,
        IEnumerable<string>? unreadable = null, IEnumerable<string>? reparsePoints = null,
        IEnumerable<string>? cloudOnly = null)
    {
        _children = (children ?? new Dictionary<string, string[]>()).ToDictionary(
            p => Key(p.Key), p => p.Value.ToHashSet(StringComparer.OrdinalIgnoreCase));
        _unreadable = (unreadable ?? []).Select(Key).ToHashSet();
        _reparse = (reparsePoints ?? []).Select(Key).ToHashSet();
        _cloud = (cloudOnly ?? []).Select(Key).ToHashSet();
    }

    private static string Key(string path) => PathKey(NormalizePath(path) ?? path);
    public bool IsReparse(string path) => _reparse.Contains(Key(path));
    public bool IsCloudOnly(string path) => _cloud.Contains(Key(path));
    public IReadOnlySet<string>? ListChildNames(string path) =>
        _unreadable.Contains(Key(path)) || IsReparse(path) || IsCloudOnly(path)
            ? null : _children.GetValueOrDefault(Key(path)) ?? [];
}
