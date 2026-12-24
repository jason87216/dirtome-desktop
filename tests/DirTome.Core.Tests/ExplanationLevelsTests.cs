using System.Text;
using DirTome.App.Services;
using DirTome.App.ViewModels;
using DirTome.Core.Ai;
using DirTome.Core.Rules;
using DirTome.Core.Services;
using DirTome.Core.Settings;
using DirTome.Core.Storage;
using DirTome.Core.Win32;

namespace DirTome.Core.Tests;

public sealed class ExplanationLevelsTests : RepositoryTest
{
    private string SettingsPath => Path.Combine(Root, "settings.json");

    [Fact]
    public void OldSettingsDefaultToFoldersAndThreeLines()
    {
        var store = new JsonSettingsStore(SettingsPath);
        File.WriteAllText(SettingsPath, """{"ShowHiddenFiles":true}""");
        var loaded = store.Load();
        Assert.True(loaded.ShowHiddenFiles);
        Assert.Equal(AiExplanationLevel.FoldersOnly, loaded.AiExplanationLevel);
        Assert.Equal(3, loaded.FilePreviewLineCount);
        Assert.Equal(new AppSettings(), loaded with { ShowHiddenFiles = false });
        foreach (var invalid in new[] { "3", "\"Unknown\"" })
        {
            File.WriteAllText(SettingsPath, $$"""{"AiExplanationLevel":{{invalid}}}""");
            Assert.Equal(AiExplanationLevel.FoldersOnly, store.Load().AiExplanationLevel);
        }
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 3)]
    [InlineData(24, 24)]
    [InlineData(123, 50)]
    public void SettingsRoundTripAndClamp(int lines, int expected)
    {
        var store = new JsonSettingsStore(SettingsPath);
        var settings = new AppSettings { AiExplanationLevel = AiExplanationLevel.ReadFilePreview, FilePreviewLineCount = lines };
        store.Save(settings);
        Assert.Contains("\"ReadFilePreview\"", File.ReadAllText(SettingsPath));
        Assert.Equal(settings with { FilePreviewLineCount = expected }, store.Load());
    }

    [Fact]
    public async Task SettingsTrackLevelAndLineChangesIndependently()
    {
        var store = new JsonSettingsStore(SettingsPath);
        var vm = new SettingsViewModel(new(), store, new InMemorySecretStore(), new HttpAiExplanationClient(),
            new Shell(), new([], null, null, false, null), Root, Database, (_, _) => { });
        foreach (var level in new[] { AiExplanationLevel.IncludeFileNames, AiExplanationLevel.ReadFilePreview, AiExplanationLevel.FoldersOnly })
        {
            vm.AiExplanationLevel = level;
            Assert.True(vm.HasUnsavedChanges);
            await vm.SaveCommand.ExecuteAsync();
            Assert.False(vm.HasUnsavedChanges);
            Assert.Equal(level, store.Load().AiExplanationLevel);
        }
        vm.FilePreviewLineCount = 0;
        Assert.Equal(1, vm.FilePreviewLineCount);
        vm.FilePreviewLineCountText = "7";
        Assert.Equal(7, vm.FilePreviewLineCount);
        vm.FilePreviewLineCount = 100;
        Assert.True(vm.HasUnsavedChanges);
        await vm.SaveCommand.ExecuteAsync();
        Assert.Equal(50, store.Load().FilePreviewLineCount);
        Assert.False(vm.HasUnsavedChanges);
    }

    private string Sample => Path.Combine(Root, "sample.txt");
    private AtlasItemSnapshot Snapshot => new(Sample, "sample.txt", AtlasItemType.File, BrowseZone.PersonalClutter,
        new(0), new(Sample, SafetyLight.White, "UNKNOWN"), null, null, false);
    private readonly DeidentifiedPromptBuilder _builder = new(new Dictionary<string, string>(), "DemoUser", "FakeHost");

    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 3)]
    [InlineData(12, 12)]
    [InlineData(55, 50)]
    public void PreviewBoundsLinesAndSkipsBom(int limit, int expected)
    {
        var lines = Enumerable.Range(1, 51).Select(i => $"資料{i}").ToArray();
        File.WriteAllLines(Sample, lines, Encoding.UTF8);
        var result = SafeFilePreviewReader.ReadPreview(Sample, limit, s => s);
        Assert.True(result.Succeeded);
        Assert.Equal(expected, result.LinesRead);
        Assert.True(result.WasTruncated);
        Assert.Equal(lines.Take(expected), result.PreviewText!.Split('\n').Select(s => s.TrimEnd('\r')));
    }

    [Fact]
    public void PreviewRespectsCharacterAndByteBoundariesWithoutSplittingUnicode()
    {
        File.WriteAllText(Sample, new string('a', 3999) + "😀後");
        var chars = SafeFilePreviewReader.ReadPreview(Sample, 20, s => s);
        Assert.True(chars.WasTruncated);
        Assert.Equal(new string('a', 3999), chars.PreviewText);
        File.WriteAllText(Sample, new string('b', 16383) + "陽\0");
        var bytes = SafeFilePreviewReader.ReadPreview(Sample, 20, s => s);
        Assert.True(bytes.Succeeded);
        Assert.True(bytes.WasTruncated);
        Assert.Equal(new string('b', 4000), bytes.PreviewText);
        File.WriteAllText(Sample, "甲\r\n乙\r丙\n");
        var shortText = SafeFilePreviewReader.ReadPreview(Sample, 5, s => s);
        Assert.False(shortText.WasTruncated);
        Assert.Equal(3, shortText.LinesRead);
    }

    [Fact]
    public void RefusesNonTextInvalidUtf8AndInvalidLocations()
    {
        foreach (var path in new[] { Root, Sample, "relative.txt", Path.Combine(Root, "..", "sample.txt") })
            Assert.False(SafeFilePreviewReader.ReadPreview(path, 5, s => s).Succeeded);
        foreach (byte[] bytes in new byte[][] { [65, 0, 66], [65, 1, 66], [65, 0xff], [65, 0xe4, 0xb8] })
        {
            File.WriteAllBytes(Sample, bytes);
            var result = SafeFilePreviewReader.ReadPreview(Sample, 20, s => s);
            Assert.False(result.Succeeded);
            Assert.Null(result.PreviewText);
            Assert.NotNull(result.FailureReason);
            Assert.Equal(_builder.Build(Snapshot), _builder.Build(Snapshot, true, 20, out var error));
            Assert.NotNull(error);
        }
    }

    [Fact]
    public void RefusesOfflineFileAndJunctionAncestorBeforeCleaning()
    {
        File.WriteAllText(Sample, "private");
        File.SetAttributes(Sample, FileAttributes.Offline);
        Assert.True(Win32FileMetadata.IsCloudPlaceholder(Sample));
        Assert.False(SafeFilePreviewReader.ReadPreview(Sample, 5, _ => throw new InvalidOperationException()).Succeeded);
        File.SetAttributes(Sample, FileAttributes.Normal);
        var target = Directory.CreateDirectory(Path.Combine(Root, "target")).FullName;
        File.WriteAllText(Path.Combine(target, "child.txt"), "private");
        var link = Path.Combine(Root, "junction");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", ["/d", "/c", "mklink", "/J", link, target]) { CreateNoWindow = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        try
        {
            Assert.False(SafeFilePreviewReader.ReadPreview(Path.Combine(link, "child.txt"), 5,
                _ => throw new InvalidOperationException()).Succeeded);
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void PreviewRedactsIdentitiesAndCredentialsAndBlocksResidualStoredKey()
    {
        string[] credentials = ["sk-0123456789_abcd", "ghp_0123456789abcdefghij", "gho_0123456789abcdefghij",
            "github_pat_0123456789_abcdefghij", "AIza0123456789abcdefghij", "AKIA0123456789ABCDEF",
            "Bearer abc.def-123==", "api_key=testvalue", "token: abc", "SECRET=something", "password: foo", "passwd=bar"];
        File.WriteAllText(Sample, "DemoUser FakeHost person@example.org\n" + string.Join('\n', credentials));
        var basic = _builder.Build(Snapshot);
        Assert.Equal(basic, _builder.Build(Snapshot, false, 20, out var noError));
        Assert.Null(noError);
        var prompt = _builder.Build(Snapshot, true, 20, out var error);
        Assert.Null(error);
        Assert.StartsWith(basic, prompt);
        foreach (var value in new[] { "DemoUser", "FakeHost", "person@example.org" }.Concat(credentials))
            Assert.DoesNotContain(value, prompt);
        Assert.Equal(credentials.Length, prompt.Split("<REDACTED>").Length - 1);
        File.WriteAllText(Sample, "unusual-saved-value");
        Assert.Equal(basic, _builder.Build(Snapshot, true, 20, out var blocked, "unusual-saved-value"));
        Assert.NotNull(blocked);
        var folder = Snapshot with { ItemType = AtlasItemType.Folder };
        Assert.Equal(_builder.Build(folder), _builder.Build(folder, true, 20, out var ignored));
        Assert.Null(ignored);
    }

    [Theory]
    [InlineData(AiExplanationLevel.FoldersOnly, false)]
    [InlineData(AiExplanationLevel.IncludeFileNames, true)]
    [InlineData(AiExplanationLevel.ReadFilePreview, true)]
    public async Task BatchExportsOnlyFolderOrFileNames(AiExplanationLevel level, bool includeFiles)
    {
        var tree = Path.Combine(Root, "batch");
        var sub = Directory.CreateDirectory(Path.Combine(tree, "sub"));
        const string marker = "NEVER_INCLUDE_THIS_TEXT";
        File.WriteAllText(Path.Combine(sub.FullName, "sample.txt"), marker);
        var exporter = new FolderTreeExporter();
        var result = await exporter.ExportAsync(tree, new(IncludeFiles: includeFiles));
        Assert.Equal(includeFiles ? 0 : 1, result.SkippedFileCount);
        Assert.Equal(includeFiles ? 2 : 1, result.Items.Count);
        Assert.Equal(includeFiles, result.Items.Any(i => i.ItemType == AtlasItemType.File));
        Assert.DoesNotContain(marker, result.PromptText);
        var vm = new BatchAiViewModel(tree, new Dictionary<string, string>(), Notes, new HttpAiExplanationClient(),
            new InMemorySecretStore(), new Shell(), new() { AiExplanationLevel = level }, () => { }, batchSize: 1);
        Assert.Equal(includeFiles, vm.IncludeFiles);
        await vm.ExportStructureCommand.ExecuteAsync();
        Assert.Equal(includeFiles ? 3 : 2, vm.TotalBatches);
        Assert.NotNull(vm.ExportSummaryText);
        var prompts = new List<string> { vm.ExportedPrompt };
        while (vm.NextBatchCommand.CanExecute(null))
        {
            vm.NextBatchCommand.Execute(null);
            prompts.Add(vm.ExportedPrompt);
        }
        Assert.All(prompts, p => Assert.DoesNotContain(marker, p));
        Assert.Equal(includeFiles, prompts.Any(p => p.Contains("sample.txt")));
        vm.IncludeFiles = !includeFiles;
        await vm.ExportStructureCommand.ExecuteAsync();
        Assert.Equal(includeFiles ? 2 : 3, vm.ExportedItemCount);
    }

    private sealed class Client : IAiExplanationClient
    {
        public string? Prompt { get; private set; }
        public Task<string> AskAsync(AppSettings settings, string? apiKey, string prompt, CancellationToken ct)
        {
            Prompt = prompt;
            return Task.FromResult("summary");
        }
        public Task<ConnectionTestResult> TestConnectionAsync(AppSettings settings, string? apiKey, CancellationToken ct)
            => throw new NotSupportedException();
    }

    private readonly Client _client = new();
    private readonly InMemorySecretStore _secrets = new();
    private static AppSettings Direct => new()
    {
        AiMode = AiConnectionMode.Ollama, AiExplanationLevel = AiExplanationLevel.ReadFilePreview, FilePreviewLineCount = 5
    };

    private async Task<InspectorViewModel> OpenAsync(AppSettings settings, ISecretStore? secrets = null)
    {
        var vm = new InspectorViewModel(Notes, () => { }, _ => { }, ex => throw ex,
            prompts: _builder, settings: settings, secrets: secrets ?? _secrets, client: _client,
            copy: _ => throw new InvalidOperationException());
        vm.Attach(new(Snapshot));
        await vm.PrepareAiPromptCommand.ExecuteAsync();
        Assert.True(vm.IsAiPanelOpen);
        return vm;
    }

    [Theory]
    [InlineData(AiConnectionMode.ManualPrompt, AiExplanationLevel.FoldersOnly)]
    [InlineData(AiConnectionMode.ManualPrompt, AiExplanationLevel.IncludeFileNames)]
    [InlineData(AiConnectionMode.LocalAgent, AiExplanationLevel.FoldersOnly)]
    [InlineData(AiConnectionMode.Ollama, AiExplanationLevel.FoldersOnly)]
    [InlineData(AiConnectionMode.OpenAiCompatible, AiExplanationLevel.FoldersOnly)]
    [InlineData(AiConnectionMode.LocalAgent, AiExplanationLevel.IncludeFileNames)]
    [InlineData(AiConnectionMode.Ollama, AiExplanationLevel.IncludeFileNames)]
    [InlineData(AiConnectionMode.OpenAiCompatible, AiExplanationLevel.IncludeFileNames)]
    public async Task RestrictedModeNeverIncludesContent(AiConnectionMode mode, AiExplanationLevel level)
    {
        File.WriteAllText(Sample, "private");
        var vm = await OpenAsync(Direct with { AiMode = mode, AiExplanationLevel = level });
        Assert.False(vm.CanIncludeFilePreview);
        Assert.NotNull(vm.FilePreviewRestrictionNotice);
        await vm.SetIncludeFilePreviewAsync(true);
        Assert.False(vm.IncludeFilePreview);
        Assert.Equal(_builder.Build(Snapshot), vm.AiPromptDraft);
    }

    [Fact]
    public async Task ManualModeLevel3AllowsSingleFileManualOptInButBlocksBatchPreview()
    {
        var tree = Path.Combine(Root, "manual-level3");
        Directory.CreateDirectory(tree);
        var doc = Path.Combine(tree, "readme.txt");
        File.WriteAllText(doc, "LINE1_VISIBLE\nLINE2\nLINE3\nLINE4_HIDDEN");
        var envFile = Path.Combine(tree, ".env");
        File.WriteAllText(envFile, "DB_PASS=secret");

        // Manual batch NEVER includes file content even at Level 3
        var manualBatch = new BatchAiViewModel(tree, new Dictionary<string, string>(), Notes, _client,
            _secrets, new Shell(), new() { AiMode = AiConnectionMode.ManualPrompt, AiExplanationLevel = AiExplanationLevel.ReadFilePreview, FilePreviewLineCount = 3 },
            () => { });
        Assert.False(manualBatch.CanIncludeFilePreview);
        Assert.False(manualBatch.IncludeFilePreview);
        await manualBatch.ExportStructureCommand.ExecuteAsync();
        Assert.DoesNotContain("LINE1_VISIBLE", manualBatch.ExportedPrompt);
        Assert.DoesNotContain("DB_PASS", manualBatch.ExportedPrompt);

        // Direct batch at Level 3 includes safe text preview (first 3 lines) and skips sensitive .env
        var directBatch = new BatchAiViewModel(tree, new Dictionary<string, string>(), Notes, _client,
            _secrets, new Shell(), new() { AiMode = AiConnectionMode.LocalAgent, AiExplanationLevel = AiExplanationLevel.ReadFilePreview, FilePreviewLineCount = 3 },
            () => { });
        Assert.True(directBatch.CanIncludeFilePreview);
        Assert.True(directBatch.IncludeFilePreview);
        await directBatch.ExportStructureCommand.ExecuteAsync();
        Assert.Contains("LINE1_VISIBLE", directBatch.ExportedPrompt);
        Assert.DoesNotContain("LINE4_HIDDEN", directBatch.ExportedPrompt);
        Assert.DoesNotContain("DB_PASS", directBatch.ExportedPrompt);

        // Manual single file at Level 3 starts unchecked (opt-in) and allows copy after user inspects
        File.WriteAllText(Sample, "SINGLE_LINE1\nSINGLE_LINE2");
        var copied = "";
        var vm = new InspectorViewModel(Notes, () => { }, _ => { }, ex => throw ex,
            prompts: _builder, settings: Direct with { AiMode = AiConnectionMode.ManualPrompt }, secrets: _secrets,
            client: _client, copy: text => copied = text);
        vm.Attach(new(Snapshot));
        await vm.PrepareAiPromptCommand.ExecuteAsync();
        Assert.True(vm.CanIncludeFilePreview);
        Assert.False(vm.IncludeFilePreview);
        await vm.SetIncludeFilePreviewAsync(true);
        Assert.True(vm.IncludeFilePreview);
        Assert.Contains("SINGLE_LINE1", vm.AiPromptDraft);
        Assert.True(vm.CopyAiPromptCommand.CanExecute(null));
        vm.CopyAiPromptCommand.Execute(null);
        Assert.Contains("SINGLE_LINE1", copied);
        vm.AiPasteDraft = "手動貼回說明";
        Assert.True(vm.SaveManualAiResponseCommand.CanExecute(null));
        await vm.SaveManualAiResponseCommand.ExecuteAsync();
        Assert.False(vm.IncludeFilePreview);
        Assert.DoesNotContain("SINGLE_LINE1", (await Notes.GetAiRecordByPathAsync(Sample))!.PromptText);
    }

    [Theory]
    [InlineData(".env")]
    [InlineData(".env.local")]
    [InlineData("server.key")]
    [InlineData("cert.pem")]
    [InlineData("id_rsa")]
    [InlineData("mcp_oauth_tokens.json")]
    [InlineData("db_password.txt")]
    public void SensitiveFileNamesAreBlockedFromPreview(string fileName)
    {
        Assert.True(SafeFilePreviewReader.IsSensitiveFileName(fileName));
        var filePath = Path.Combine(Root, fileName);
        File.WriteAllText(filePath, "TOP_SECRET_LINE");
        var res = SafeFilePreviewReader.ReadPreview(filePath, 3, s => s);
        Assert.False(res.Succeeded);
        Assert.Null(res.PreviewText);
    }

    [Theory]
    [InlineData(AiConnectionMode.LocalAgent)]
    [InlineData(AiConnectionMode.Ollama)]
    [InlineData(AiConnectionMode.OpenAiCompatible)]
    public async Task SingleDirectAskAutoPreviewsAtLevel3AndKeepsStoredPromptClean(AiConnectionMode mode)
    {
        File.WriteAllText(Sample, "DemoUser FakeHost foo@example.org\n2\n3\n4\nVISIBLE_LINE\nPRIVATE_LINE");
        var vm = await OpenAsync(Direct with { AiMode = mode });
        Assert.True(vm.IsFileSelection);
        Assert.True(vm.CanIncludeFilePreview);
        Assert.Null(vm.FilePreviewRestrictionNotice);
        Assert.True(vm.IncludeFilePreview);
        Assert.Contains("VISIBLE_LINE", vm.AiPromptDraft);
        Assert.DoesNotContain("PRIVATE_LINE", vm.AiPromptDraft);
        Assert.DoesNotContain("DemoUser", vm.AiPromptDraft);
        Assert.DoesNotContain("FakeHost", vm.AiPromptDraft);
        Assert.DoesNotContain("foo@example.org", vm.AiPromptDraft);
        Assert.True(vm.AskAiDirectCommand.CanExecute(null));
        var sent = vm.AiPromptDraft;
        await vm.AskAiDirectCommand.ExecuteAsync();
        Assert.Equal(sent, _client.Prompt);
        var savedPrompt = (await Notes.GetAiRecordByPathAsync(Sample))?.PromptText ?? "";
        Assert.DoesNotContain("VISIBLE_LINE", savedPrompt);
    }

    [Fact]
    public async Task SelectionSettingsAndCloseDiscardPreviewAndNotifyBindings()
    {
        File.WriteAllText(Sample, "private");
        var basic = _builder.Build(Snapshot);
        var vm = await OpenAsync(Direct);
        var changed = new HashSet<string?>();
        vm.PropertyChanged += (_, args) => changed.Add(args.PropertyName);
        Assert.True(vm.IncludeFilePreview);
        vm.IncludeFilePreview = false;
        Assert.Equal(basic, vm.AiPromptDraft);
        await vm.SetIncludeFilePreviewAsync(true);
        vm.UpdateSettings(Direct with { FilePreviewLineCount = 30 });
        Assert.Equal(30, vm.ConfiguredPreviewLines);
        Assert.False(vm.IncludeFilePreview);
        Assert.Equal(basic, vm.AiPromptDraft);
        await vm.SetIncludeFilePreviewAsync(true);
        vm.UpdateSettings(new());
        Assert.Equal(AiExplanationLevel.FoldersOnly, vm.CurrentExplanationLevel);
        Assert.False(vm.IncludeFilePreview);
        Assert.Equal(basic, vm.AiPromptDraft);
        Assert.Contains(nameof(vm.CurrentExplanationLevel), changed);
        Assert.Contains(nameof(vm.ConfiguredPreviewLines), changed);
        Assert.Contains(nameof(vm.CanIncludeFilePreview), changed);
        Assert.Contains(nameof(vm.FilePreviewRestrictionNotice), changed);
        vm.UpdateSettings(Direct);
        await vm.SetIncludeFilePreviewAsync(true);
        vm.CloseAiPanelCommand.Execute(null);
        Assert.False(vm.IncludeFilePreview);
        Assert.Empty(vm.AiPromptDraft);
        await vm.PrepareAiPromptCommand.ExecuteAsync();
        Assert.True(vm.IncludeFilePreview);
        changed.Clear();
        vm.Attach(new(Snapshot with { ItemType = AtlasItemType.Folder }));
        Assert.False(vm.IncludeFilePreview);
        Assert.False(vm.CanIncludeFilePreview);
        Assert.False(vm.IsFileSelection);
        Assert.Null(vm.FilePreviewRestrictionNotice);
        Assert.Empty(vm.AiPromptDraft);
        Assert.Contains(nameof(vm.IsFileSelection), changed);
        Assert.Contains(nameof(vm.IncludeFilePreview), changed);
        foreach (var item in new[] { Snapshot with { IsMissing = true }, Snapshot with { Metadata = new(0x400) },
                     Snapshot with { Metadata = new(0x400000) } })
        {
            vm.Attach(new(item));
            Assert.False(vm.CanIncludeFilePreview);
            Assert.NotNull(vm.FilePreviewRestrictionNotice);
        }
    }

    [Fact]
    public async Task FailedPreviewRevertsToStructureEvenForLocalAiWithSavedKey()
    {
        _secrets.SetSecret(ISecretStore.OpenAiApiKey, "stored-value");
        var vm = await OpenAsync(Direct);
        var basic = vm.AiPromptDraft;
        foreach (var data in new[] { "text\0binary", "contains stored-value" })
        {
            File.WriteAllText(Sample, data);
            await vm.SetIncludeFilePreviewAsync(true);
            Assert.False(vm.IncludeFilePreview);
            Assert.Equal(basic, vm.AiPromptDraft);
            Assert.NotNull(vm.AiErrorMessage);
            Assert.Null(_client.Prompt);
        }
    }

    private sealed class PausedSecrets : ISecretStore
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? GetSecret(string key)
        {
            Started.TrySetResult();
            Resume.Task.Wait(TimeSpan.FromSeconds(10));
            return null;
        }
        public bool HasSecret(string key) => false;
        public void SetSecret(string key, string secret) => throw new NotSupportedException();
        public void DeleteSecret(string key) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LatePreviewCannotSurviveDeselectionOrUnchecking(bool switchItem)
    {
        File.WriteAllText(Sample, "private");
        var secrets = new PausedSecrets();
        var vm = await OpenAsync(Direct with { AiMode = AiConnectionMode.ManualPrompt }, secrets);
        var pending = vm.SetIncludeFilePreviewAsync(true);
        try
        {
            await secrets.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(vm.IsAiBusy);
            Assert.False(vm.AskAiDirectCommand.CanExecute(null));
            Assert.False(vm.CopyAiPromptCommand.CanExecute(null));
            if (switchItem) vm.Attach(null);
            else vm.IncludeFilePreview = false;
        }
        finally { secrets.Resume.TrySetResult(); }
        await pending;
        Assert.False(vm.IsAiBusy);
        Assert.False(vm.IncludeFilePreview);
        Assert.Equal(switchItem ? "" : _builder.Build(Snapshot), vm.AiPromptDraft);
    }

    [Fact]
    public void IdentityReplacementCannotBreakCredentialDetection()
    {
        File.WriteAllText(Sample, "password=private-value\nsk-abc1234567890123456\n");
        var builder = new DeidentifiedPromptBuilder(new Dictionary<string, string>(), "pass", "abc");
        var prompt = builder.Build(Snapshot, true, 5, out var error);
        Assert.Null(error);
        Assert.DoesNotContain("private-value", prompt);
        Assert.DoesNotContain("1234567890123456", prompt);
    }

    [Fact]
    public void StoredKeyCannotLeakAcrossCharacterCutoff()
    {
        const string key = "saved-value-with-custom-format";
        File.WriteAllText(Sample, new string('x', 3980) + key);
        var result = SafeFilePreviewReader.ReadPreview(Sample, 5, s => s, key);
        Assert.False(result.Succeeded);
        Assert.Null(result.PreviewText);
    }

    [Fact]
    public async Task LockRevokesConsentAndSentExcerptIsNotSavedInPrompt()
    {
        File.WriteAllText(Sample, "unique-content-marker");
        var basic = _builder.Build(Snapshot);
        var vm = await OpenAsync(Direct);
        Assert.True(vm.IncludeFilePreview);
        vm.Lock(true);
        Assert.False(vm.IncludeFilePreview);
        Assert.Equal(basic, vm.AiPromptDraft);
        vm.Lock(false);
        await vm.SetIncludeFilePreviewAsync(true);
        await vm.AskAiDirectCommand.ExecuteAsync();
        Assert.Contains("unique-content-marker", _client.Prompt);
        Assert.Equal(basic, (await Notes.GetAiRecordByPathAsync(Sample))?.PromptText);
    }

    private sealed class Shell : IPlatformShellService
    {
        public void CopyText(string text) => throw new NotSupportedException();
        public void OpenInExplorer(string path, bool selectFile) => throw new NotSupportedException();
        public string? PickFile() => null;
        public string? PickFolder() => null;
        public void OpenSource(string url) => throw new NotSupportedException();
    }
}
