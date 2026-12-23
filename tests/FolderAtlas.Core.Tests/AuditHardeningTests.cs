using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FolderAtlas.App.Services;
using FolderAtlas.App.ViewModels;
using FolderAtlas.Cli;
using FolderAtlas.Core.Ai;
using FolderAtlas.Core.Probe;
using FolderAtlas.Core.Rules;
using FolderAtlas.Core.Services;
using FolderAtlas.Core.Settings;
using FolderAtlas.Core.Storage;
using FolderAtlas.Core.Win32;

namespace FolderAtlas.Core.Tests;

public sealed class AuditHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "FolderAtlasAuditFix_" + Guid.NewGuid().ToString("N"));

    public AuditHardeningTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        if (!Directory.Exists(_root)) return;
        // Remove any junctions first before recursive delete.
        foreach (var dir in Directory.GetDirectories(_root))
        {
            if (Win32FileMetadata.IsReparsePoint(dir)) Directory.Delete(dir);
        }
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task M1_RejectsSavedApiKeyPastedIntoSettingsOrManualAiPaste()
    {
        const string fakeKey = "test-secret-key-987654321";
        var dbPath = Path.Combine(_root, "user.db");
        var settingsPath = Path.Combine(_root, "settings.json");
        var repo = new SqliteNoteRepository(dbPath);
        var store = new JsonSettingsStore(settingsPath);
        var secrets = new MemorySecretStore(fakeKey);
        var shell = new NullShell();
        var client = new StubAiClient();

        // 1. SettingsViewModel blocks saved key pasted into model name even when ApiKeyInput is blank.
        var settingsVm = new SettingsViewModel(new AppSettings(), store, secrets, client, shell,
            new([], null, null, false, null), _root, dbPath, (_, _) => { });
        Assert.True(settingsVm.HasSavedApiKey);
        settingsVm.OpenAiModel = $"prefix-{fakeKey}";
        await settingsVm.SaveCommand.ExecuteAsync(null);
        Assert.Contains("金鑰", settingsVm.StatusMessage);
        Assert.False(File.Exists(settingsPath));

        // 2. InspectorViewModel blocks saved key in manual paste answer.
        var inspector = new InspectorViewModel(repo, () => { }, _ => { }, _ => { }, repo,
            new DeidentifiedPromptBuilder(new Dictionary<string, string>()), client, secrets, _ => { }, new AppSettings());
        var entry = new AtlasEntryViewModel(new AtlasItemSnapshot("D:/Demo/a.txt", "a.txt", AtlasItemType.File,
            BrowseZone.PersonalClutter, new FileMetadata(0), new("D:/Demo/a.txt", SafetyLight.White, "FILE_NO_RULE"),
            null, null, false));
        inspector.Attach(entry);
        inspector.AiPasteDraft = $"answer contains {fakeKey}";
        await inspector.SaveManualAiResponseCommand.ExecuteAsync(null);
        Assert.Contains("金鑰", inspector.AiErrorMessage);
        Assert.Null(await repo.GetAiRecordByPathAsync("D:/Demo/a.txt"));
    }

    [Fact]
    public void M2_BlocksJunctionsInSqliteSettingsAndDirectLoadGzip()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Directory.CreateDirectory(Path.Combine(_root, "real-target")).FullName;
        var junction = Path.Combine(_root, "link-dir");
        using (var proc = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junction}\" \"{target}\"")
        {
            CreateNoWindow = true,
            UseShellExecute = false
        })!)
        {
            proc.WaitForExit(5000);
            Assert.Equal(0, proc.ExitCode);
        }

        // 1. SqliteNoteRepository refuses junction path.
        Assert.Throws<IOException>(() => new SqliteNoteRepository(Path.Combine(junction, "user.db")));
        Assert.False(File.Exists(Path.Combine(target, "user.db")));

        // 2. JsonSettingsStore refuses junction path.
        var store = new JsonSettingsStore(Path.Combine(junction, "settings.json"));
        Assert.Throws<IOException>(() => store.Save(new AppSettings()));
        Assert.False(File.Exists(Path.Combine(target, "settings.json")));

        // 3. Direct RuleBundleLoader.LoadGzip refuses junction path.
        var gzTarget = Path.Combine(target, "bundle.json.gz");
        using (var gz = new GZipStream(File.Create(gzTarget), CompressionLevel.Fastest))
        {
            var bytes = Encoding.UTF8.GetBytes("""{"schema":1,"platform":"windows","locale":"zh-TW","rules":[]}""");
            gz.Write(bytes);
        }
        Assert.Throws<IOException>(() => RuleBundleLoader.LoadGzip(Path.Combine(junction, "bundle.json.gz")));
    }

    [Fact]
    public void L1_PreservesKnownChineseMessagesWithTechnicalTermsWhileMaskingEnglishExceptions()
    {
        Assert.Equal("無法啟用備註資料庫的 WAL 模式。",
            UserErrorFormatter.Format(new IOException("無法啟用備註資料庫的 WAL 模式。")));
        Assert.Equal("僅支援 HTTPS 來源連結。",
            UserErrorFormatter.Format(new ArgumentException("僅支援 HTTPS 來源連結。")));

        var mixed = UserErrorFormatter.Format(new IOException("The process cannot access 'C:\\Users\\報表.xlsx'."));
        Assert.DoesNotContain("The process cannot access", mixed);
        Assert.Contains("暫時無法讀取", mixed);
    }

    [Fact]
    public async Task L2_CliFormatsCorruptDatabaseErrorInFriendlyChinese()
    {
        var badDb = Path.Combine(_root, "corrupt.db");
        File.WriteAllText(badDb, "this is not a sqlite file");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var runner = new CliRunner(stdout, stderr, TextReader.Null);

        var code = await runner.RunAsync(["hotspots", "--db", badDb]);
        Assert.Equal(1, code);
        var err = stderr.ToString();
        Assert.DoesNotContain("SQLite Error", err);
        Assert.Contains("備註資料暫時無法讀取或儲存", err);
    }

    [Fact]
    public async Task L3_MasksEmailAddressesInFilenamesAndChildNamesAndAddsCliPromptNotice()
    {
        var dir = Directory.CreateDirectory(Path.Combine(_root, "mail-folder")).FullName;
        var file = Path.Combine(dir, "alice.smith@example.org-invoice.pdf");
        File.WriteAllText(file, "content");

        var folders = new Dictionary<string, string>();
        var builder = new DeidentifiedPromptBuilder(folders, userName: "Nobody", computerName: "NoHost");

        var fileNorm = WindowsPathHelper.NormalizePath(file)!;
        var fileSnap = new AtlasItemSnapshot(fileNorm, Path.GetFileName(file), AtlasItemType.File,
            BrowseZone.PersonalClutter, new FileMetadata(0), new(fileNorm, SafetyLight.White, "FILE_NO_RULE"),
            null, null, false);
        var filePrompt = builder.Build(fileSnap);
        Assert.DoesNotContain("alice.smith@example.org", filePrompt);
        Assert.Contains("<EMAIL>", filePrompt);

        var dirNorm = WindowsPathHelper.NormalizePath(dir)!;
        var dirSnap = new AtlasItemSnapshot(dirNorm, Path.GetFileName(dir), AtlasItemType.Folder,
            BrowseZone.PersonalClutter, new FileMetadata(0x10), new(dirNorm, SafetyLight.White, "NO_RULE"),
            null, null, false);
        var dirPrompt = builder.Build(dirSnap);
        Assert.DoesNotContain("alice.smith@example.org", dirPrompt);
        Assert.Contains("<EMAIL>", dirPrompt);

        // CLI prompt --json includes privacy notice and scrubbed prompt.
        var dbPath = Path.Combine(_root, "cli.db");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await new CliRunner(stdout, stderr, TextReader.Null).RunAsync(["prompt", file, "--json", "--db", dbPath]);
        Assert.Equal(0, code);
        using var doc = JsonDocument.Parse(stdout.ToString());
        Assert.DoesNotContain("alice.smith@example.org", doc.RootElement.GetProperty("prompt").GetString()!);
        Assert.Contains("私人資訊", doc.RootElement.GetProperty("notice").GetString()!);
    }

    private sealed class MemorySecretStore(string? initial) : ISecretStore
    {
        private string? _secret = initial;
        public string? GetSecret(string key) => _secret;
        public void SetSecret(string key, string secret) => _secret = secret;
        public void DeleteSecret(string key) => _secret = null;
        public bool HasSecret(string key) => !string.IsNullOrEmpty(_secret);
    }

    private sealed class NullShell : IPlatformShellService
    {
        public string? PickFolder() => null;
        public string? PickFile() => null;
        public string? PickFile(string? filter) => null;
        public void OpenInExplorer(string path, bool selectFile = false) { }
        public void OpenFolder(string path) { }
        public void OpenSource(string url) { }
        public void CopyText(string text) { }
    }

    private sealed class StubAiClient : IAiExplanationClient
    {
        public Task<string> AskAsync(AppSettings settings, string? apiKey, string prompt, CancellationToken token = default) =>
            Task.FromResult("ok");
        public Task<ConnectionTestResult> TestConnectionAsync(AppSettings settings, string? apiKey, CancellationToken token = default) =>
            Task.FromResult(new ConnectionTestResult(true, "ok", []));
    }
}
