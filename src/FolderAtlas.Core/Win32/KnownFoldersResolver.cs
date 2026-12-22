using System.Runtime.InteropServices;

namespace FolderAtlas.Core.Win32;

public interface IKnownFoldersResolver
{
    IReadOnlyDictionary<string, string> Resolve();
}

public sealed class KnownFoldersResolver : IKnownFoldersResolver
{
    internal static readonly IReadOnlyDictionary<string, Guid> Ids = new Dictionary<string, Guid>
    {
        ["LocalAppData"] = new("F1B32785-6FBA-4FCF-9D55-7B8E7F157091"),
        ["LocalAppDataLow"] = new("A520A1A4-1780-4FF6-BD18-167343C5AF16"),
        ["RoamingAppData"] = new("3EB685DB-65F9-4CF6-A03A-E3EF65729F3D"),
        ["UserProfile"] = new("5E6C858F-0E22-4760-9AFE-EA3317B67173"),
        ["Documents"] = new("FDD39AD0-238F-46AF-ADB4-6C85480369C7"),
        ["Downloads"] = new("374DE290-123F-4565-9164-39C4925E467B"),
        ["Desktop"] = new("B4BFCC3A-DB2C-424C-B029-7FE99A87C641"),
        ["SavedGames"] = new("4C5C32FF-BB9D-43B0-B5B4-2D72E54EAAA4"),
        ["ProgramFiles"] = new("6D809377-6AF0-444B-8957-A3773F02200E"),
        ["ProgramFilesX86"] = new("7C5A40EF-A0FB-4BFC-874A-C0F2E0B9FA8E"),
        ["ProgramData"] = new("62AB5D82-FDC1-4DC3-A9DD-070D1D495D97"),
        ["Windows"] = new("F38BF404-1D43-42F2-9305-67DE0B28FC23")
    };

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out nint path);

    public IReadOnlyDictionary<string, string> Resolve()
    {
        var folders = new Dictionary<string, string>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var (name, id) in Ids)
            {
                var result = SHGetKnownFolderPath(id, 0, 0, out var buffer);
                try
                {
                    if (result == 0 && WindowsPathHelper.NormalizePath(Marshal.PtrToStringUni(buffer)) is { } path)
                        folders[name] = path;
                }
                finally { Marshal.FreeCoTaskMem(buffer); }
            }
        }
        if (folders.TryGetValue("Windows", out var windows) && windows.Length >= 2 && char.IsAsciiLetter(windows[0]) && windows[1] == ':')
            folders["SystemDrive"] = char.ToUpperInvariant(windows[0]) + ":";
        else if (Environment.GetEnvironmentVariable("SystemDrive")?.Trim().TrimEnd('\\', '/') is { Length: 2 } envDrive
            && char.IsAsciiLetter(envDrive[0]) && envDrive[1] == ':')
            folders["SystemDrive"] = char.ToUpperInvariant(envDrive[0]) + ":";
        if (WindowsPathHelper.NormalizePath(Path.GetTempPath()) is { } temp) folders["Temp"] = temp;
        return folders;
    }
}
