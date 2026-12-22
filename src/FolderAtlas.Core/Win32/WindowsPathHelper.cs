namespace FolderAtlas.Core.Win32;

public static class WindowsPathHelper
{
    public static string? NormalizePath(string? rawPath)
    {
        if (string.IsNullOrEmpty(rawPath)) return null;
        var path = rawPath.Trim();
        if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(@"\\.\", StringComparison.Ordinal)) return null;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
        path = path.Replace('\\', '/');
        if (path.StartsWith("//", StringComparison.Ordinal)) return null;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Contains("..")) return null;
        var result = string.Join('/', segments);
        if (path.StartsWith('/') || result.Length == 0) return "/" + result;
        if (result.Length >= 2 && result[1] == ':' && char.IsAsciiLetter(result[0]))
            return char.ToUpperInvariant(result[0]) + ":/" + result[2..].TrimStart('/');
        return result;
    }

    public static string PathKey(string normalizedPath) => normalizedPath.ToLowerInvariant();

    public static string? ParentOf(string path)
    {
        var i = path.TrimEnd('/').LastIndexOf('/');
        if (i <= 0) return null;
        return i == 2 && path[1] == ':' ? path[..3] : path[..i];
    }

    public static string DisplayName(string path) => path.EndsWith('/') ? path : path[(path.LastIndexOf('/') + 1)..];

    public static HashSet<string> BuildHardProtectedRoots(IReadOnlyDictionary<string, string> folders)
    {
        HashSet<string> roots = new(StringComparer.OrdinalIgnoreCase);
        for (var drive = 'a'; drive <= 'z'; drive++) roots.Add($"{drive}:/");
        foreach (var name in new[] { "Windows", "UserProfile", "ProgramFiles", "ProgramFilesX86", "ProgramData" })
            if (folders.TryGetValue(name, out var path) && NormalizePath(path) is { } norm)
                roots.Add(PathKey(norm));
        return roots;
    }

    public static bool IsHardProtected(string path, IReadOnlySet<string> roots)
    {
        var key = PathKey(path);
        var prefix = key.EndsWith('/') ? key : key + "/";
        return roots.Contains(key) || roots.Any(root => root.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
}
