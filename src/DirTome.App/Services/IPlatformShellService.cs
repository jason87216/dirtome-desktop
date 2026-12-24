namespace DirTome.App.Services;

public interface IPlatformShellService
{
    string? PickFolder();
    string? PickFile();
    string? PickFile(string? filter = null) => PickFile();
    string? SaveFile(string defaultFileName, string? filter = null) => null;
    void OpenUninstallSettings() => throw new NotSupportedException();
    void CopyText(string text) => throw new NotSupportedException();
    void OpenFolder(string path) => OpenInExplorer(path);
    void OpenInExplorer(string path, bool selectFile = false);
    void OpenSource(string url);
}
