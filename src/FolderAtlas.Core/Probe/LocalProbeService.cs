using Microsoft.Win32;
using System.Security;
using static FolderAtlas.Core.Win32.WindowsPathHelper;

namespace FolderAtlas.Core.Probe;

public sealed record InstalledAppEntry(string DisplayName, string Publisher, string? InstallLocation);
public sealed record ProbeHit(string Kind, string DisplayName, string Publisher);

public sealed class LocalProbeService
{
    private readonly Dictionary<string, InstalledAppEntry> _locations = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, InstalledAppEntry> _tokens = new(StringComparer.OrdinalIgnoreCase);

    public LocalProbeService(IEnumerable<InstalledAppEntry> entries, IReadOnlyDictionary<string, string> folders)
    {
        var dirty = BuildHardProtectedRoots(folders);
        foreach (var path in folders.Values)
            if (NormalizePath(path) is { } root) dirty.Add(root);

        foreach (var app in entries)
        {
            if (app.InstallLocation?.Trim() is [_, ':', '/' or '\\', ..] raw
                && NormalizePath(raw) is { } location && char.IsAsciiLetter(location[0])
                && !dirty.Contains(location) && location.IndexOfAny(['"', '*', '?', '<', '>', '|', ':', '\0'], 2) < 0
                && !location.Split('/').Contains("."))
                _locations.TryAdd(location, app);
            foreach (var name in new[] { app.DisplayName, app.Publisher })
                if (Token(name) is { Length: >= 4 } token) _tokens.TryAdd(token, app);
        }
    }

    private static string Token(string value) => new(value.Where(char.IsAsciiLetterOrDigit).ToArray());

    public ProbeHit? Lookup(string path)
    {
        if (NormalizePath(path) is not { } norm) return null;
        if (_locations.TryGetValue(norm, out var app)) return new("install_location", app.DisplayName, app.Publisher);
        return _tokens.TryGetValue(Token(DisplayName(norm)), out app)
            ? new("name_or_publisher", app.DisplayName, app.Publisher) : null;
    }

    public static LocalProbeService FromWindowsRegistry(IReadOnlyDictionary<string, string> folders)
    {
        var entries = new List<InstalledAppEntry>();
        if (!OperatingSystem.IsWindows()) return new(entries, folders);
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        var locations = new[]
        {
            (Registry.LocalMachine, uninstall),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.CurrentUser, uninstall)
        };
        foreach (var (hive, path) in locations)
        {
            try
            {
                using var root = hive.OpenSubKey(path);
                if (root == null) continue;
                foreach (var name in root.GetSubKeyNames())
                {
                    try
                    {
                        using var key = root.OpenSubKey(name);
                        if (key == null) continue;
                        string Value(string field) => (key.GetValue(field, null,
                            RegistryValueOptions.DoNotExpandEnvironmentNames) as string)?.Trim() ?? "";
                        var display = Value("DisplayName");
                        if (display.Length > 0) entries.Add(new(display, Value("Publisher"), Value("InstallLocation")));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException) { }
        }
        return new(entries, folders);
    }
}
