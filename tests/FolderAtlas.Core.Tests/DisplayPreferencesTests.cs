using FolderAtlas.App.Services;
using FolderAtlas.App.ViewModels;
using FolderAtlas.Core.Ai;
using FolderAtlas.Core.Probe;
using FolderAtlas.Core.Services;
using FolderAtlas.Core.Settings;
using FolderAtlas.Core.Storage;
using FolderAtlas.Core.Win32;

namespace FolderAtlas.Core.Tests;

public sealed class DisplayPreferencesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "FolderAtlasDisplay_" + Guid.NewGuid().ToString("N"));
    private readonly string _dbPath;
    private readonly string _settingsPath;

    public DisplayPreferencesTests()
    {
        Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "user.db");
        _settingsPath = Path.Combine(_root, "settings.json");
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void SettingsStoreRoundTripsDisplayPreferencesAndPinnedFolders()
    {
        var store = new JsonSettingsStore(_settingsPath);
        var saved = new AppSettings
        {
            ShowHiddenFiles = true,
            DefaultSortField = EntrySortField.Modified,
            DefaultSortDescending = true,
            SortDownloadsByModifiedDesc = false,
            PinnedFolders = ["D:/Projects", "d:/projects", "E:/Archive"]
        };

        store.Save(saved);
        var loaded = store.Load();

        Assert.True(loaded.ShowHiddenFiles);
        Assert.Equal(EntrySortField.Modified, loaded.DefaultSortField);
        Assert.True(loaded.DefaultSortDescending);
        Assert.False(loaded.SortDownloadsByModifiedDesc);
        Assert.Equal(["D:/Projects", "E:/Archive"], loaded.PinnedFolders);
    }

    [Fact]
    public void SettingsStoreLoadsLegacySettingsWithoutDisplayKeys()
    {
        File.WriteAllText(_settingsPath, """{"AiMode":"ManualPrompt","OpenAiBaseUrl":"https://api.openai.com/v1","OpenAiModel":"gpt-4o-mini","OllamaBaseUrl":"http://127.0.0.1:11434","OllamaModel":"qwen2.5:7b"}""");
        var loaded = new JsonSettingsStore(_settingsPath).Load();

        Assert.False(loaded.ShowHiddenFiles);
        Assert.Equal(EntrySortField.Name, loaded.DefaultSortField);
        Assert.False(loaded.DefaultSortDescending);
        Assert.True(loaded.SortDownloadsByModifiedDesc);
        Assert.Empty(loaded.PinnedFolders);
    }

    [Fact]
    public async Task BrowserReturnsFileSizeAndModifiedTimeButNeverComputesFolderSize()
    {
        var dir = Path.Combine(_root, "sample");
        var sub = Path.Combine(dir, "child-folder");
        Directory.CreateDirectory(sub);
        var nested = Path.Combine(sub, "nested.bin");
        File.WriteAllBytes(nested, new byte[4096]);
        var visibleFile = Path.Combine(dir, "report.txt");
        File.WriteAllText(visibleFile, "hello world");
        var hiddenFile = Path.Combine(dir, "secret.ini");
        File.WriteAllText(hiddenFile, "hidden");
        File.SetAttributes(hiddenFile, File.GetAttributes(hiddenFile) | FileAttributes.Hidden);

        var repo = new SqliteNoteRepository(_dbPath);
        var browser = new FolderBrowserService(repo, new Dictionary<string, string>(), [], new LocalProbeService([], new Dictionary<string, string>()));

        var visibleOnly = await browser.BrowseAsync(dir, includeHidden: false);
        Assert.DoesNotContain(visibleOnly, x => x.DisplayName == "secret.ini");

        var all = await browser.BrowseAsync(dir, includeHidden: true);
        var folderSnap = Assert.Single(all, x => x.DisplayName == "child-folder");
        var fileSnap = Assert.Single(all, x => x.DisplayName == "report.txt");
        var hiddenSnap = Assert.Single(all, x => x.DisplayName == "secret.ini");

        Assert.Null(folderSnap.FileSizeBytes);
        Assert.NotNull(folderSnap.LastModifiedUtc);
        Assert.Equal(11, fileSnap.FileSizeBytes);
        Assert.NotNull(fileSnap.LastModifiedUtc);
        Assert.True(hiddenSnap.IsHidden);
    }

    [Fact]
    public async Task MainViewModelSupportsSortingHiddenToggleAndPinnedFolders()
    {
        var downloads = Path.Combine(_root, "Downloads");
        var work = Path.Combine(_root, "Work");
        Directory.CreateDirectory(downloads);
        Directory.CreateDirectory(work);

        var older = Path.Combine(downloads, "a-older.txt");
        var newer = Path.Combine(downloads, "z-newer.pdf");
        var hidden = Path.Combine(downloads, "desktop.ini");
        File.WriteAllBytes(older, new byte[500]);
        File.WriteAllBytes(newer, new byte[50]);
        File.WriteAllText(hidden, "[.ShellClassInfo]");
        File.SetLastWriteTimeUtc(older, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(newer, new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc));
        File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);

        var folders = new Dictionary<string, string>
        {
            ["Downloads"] = WindowsPathHelper.NormalizePath(downloads)!
        };
        var repo = new SqliteNoteRepository(_dbPath);
        var store = new JsonSettingsStore(_settingsPath);
        var shell = new FakeShell(work);
        var browser = new FolderBrowserService(repo, folders, [], new LocalProbeService([], folders));
        var vm = new MainViewModel(browser, repo, shell, folders, store, new InMemorySecretStore(), repo, new FakeAiClient());

        await vm.InitializeAsync();

        // Downloads defaults to Modified descending and hides hidden files by default.
        Assert.Equal(EntrySortField.Modified, vm.SortField);
        Assert.True(vm.SortDescending);
        Assert.False(vm.ShowHiddenFiles);
        Assert.Equal(1, vm.HiddenItemCount);
        Assert.Equal(["z-newer.pdf", "a-older.txt"], vm.Entries.Select(e => e.DisplayName).ToArray());

        // Toggle hidden files on -> immediately visible and persisted.
        vm.ToggleHiddenFilesCommand.Execute(null);
        Assert.True(vm.ShowHiddenFiles);
        Assert.Equal(0, vm.HiddenItemCount);
        Assert.Contains(vm.Entries, e => e.DisplayName == "desktop.ini");
        Assert.True(store.Load().ShowHiddenFiles);

        // Sort by size descending -> larger file first.
        vm.SetSortFieldCommand.Execute(EntrySortField.Size);
        Assert.Equal(EntrySortField.Size, vm.SortField);
        Assert.True(vm.SortDescending);
        Assert.Equal("a-older.txt", vm.Entries[0].DisplayName);

        // Click Size again -> ascending.
        vm.SetSortFieldCommand.Execute(EntrySortField.Size);
        Assert.False(vm.SortDescending);

        // Built-in Downloads cannot be pinned, custom Work folder can be pinned and unpinned.
        Assert.False(vm.CanPinCurrentFolder);
        await vm.NavigateAsync(work);
        Assert.Equal(EntrySortField.Name, vm.SortField);
        Assert.False(vm.SortDescending);
        Assert.True(vm.CanPinCurrentFolder);
        Assert.False(vm.IsCurrentFolderPinned);

        vm.TogglePinCurrentFolderCommand.Execute(null);
        Assert.True(vm.IsCurrentFolderPinned);
        Assert.Single(vm.PinnedHotspots);
        Assert.Equal("Work", vm.PinnedHotspots[0].Title);
        Assert.Single(store.Load().PinnedFolders);

        vm.PinnedHotspots[0].RemoveCommand!.Execute(null);
        Assert.False(vm.IsCurrentFolderPinned);
        Assert.Empty(vm.PinnedHotspots);
        Assert.Empty(store.Load().PinnedFolders);
    }

    private sealed class FakeShell(string folder) : IPlatformShellService
    {
        public string? PickFolder() => folder;
        public string? PickFile() => null;
        public string? PickFile(string? filter) => null;
        public void OpenInExplorer(string path, bool selectFile = false) { }
        public void OpenFolder(string path) { }
        public void OpenSource(string url) { }
        public void CopyText(string text) { }
    }

    private sealed class InMemorySecretStore : ISecretStore
    {
        public string? GetSecret(string key) => null;
        public void SetSecret(string key, string secret) { }
        public void DeleteSecret(string key) { }
        public bool HasSecret(string key) => false;
    }

    private sealed class FakeAiClient : IAiExplanationClient
    {
        public Task<string> AskAsync(AppSettings settings, string? apiKey, string prompt, CancellationToken token = default) =>
            Task.FromResult("ok");
        public Task<ConnectionTestResult> TestConnectionAsync(AppSettings settings, string? apiKey, CancellationToken token = default) =>
            Task.FromResult(new ConnectionTestResult(true, "ok", []));
    }
}
