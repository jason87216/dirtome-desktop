using DirTome.App.Services;
using DirTome.App.ViewModels;
using DirTome.Core.Ai;
using DirTome.Core.Rules;
using DirTome.Core.Services;
using DirTome.Core.Settings;
using DirTome.Core.Storage;
using DirTome.Core.Win32;

namespace DirTome.Core.Tests;

public class BatchAiAndRecycleViewModelTests : RepositoryTest
{
    [Fact]
    public async Task ExplainedKeysOnlyIncludeDescendantAiRecordsWithLiteralFolderPrefix()
    {
        await Notes.SaveAiRecordsBatchAsync(
            [new("D:/A%_/sub/FILE", AtlasItemType.File, "用途"),
             new("D:/A%_", AtlasItemType.Folder, "根"),
             new("D:/A%_other/x", AtlasItemType.File, "旁支"),
             new("D:/Abc/x", AtlasItemType.File, "其他")], AiSourceMode.ManualPaste, "", "", "");
        await Notes.UpsertNoteAsync("D:/A%_/memo", AtlasItemType.File, "私人", []);
        IAiRecordRepository repository = Notes;
        Assert.Equal("d:/a%_/sub/file", Assert.Single(await repository.GetAiRecordPathKeysUnderFolderAsync(@"d:\a%_\")));
        Assert.Equal(4, (await repository.GetAiRecordPathKeysUnderFolderAsync("D:/")).Count);
    }

    private const string Key = "fake-key-for-tests";
    private const string Reply = """[{"path":"doc.txt","summary":"範例說明"}]""";
    private readonly Shell _shell = new();
    private readonly Client _client = new();
    private readonly InMemorySecretStore _secrets = new();
    private int _commits;
    private string Tree => Path.Combine(Root, "tree");
    private string Doc => Path.Combine(Tree, "doc.txt");
    private static readonly Rule ProgramRule = new("app", "self", new(["**/tool-*"], [], [], []), false,
        new("program", "false", "manual"), new("工具程式", "", "將無法啟動", "", "zh-TW"), [], "", false);

    public BatchAiAndRecycleViewModelTests()
    {
        Directory.CreateDirectory(Tree);
        File.WriteAllText(Doc, "不應讀取檔案內容");
        _secrets.SetSecret(ISecretStore.OpenAiApiKey, Key);
    }

    private sealed class Shell : IPlatformShellService
    {
        public string? Copied, FileName;
        public int SettingsOpened;
        public void CopyText(string text) => Copied = text;
        public string? SaveFile(string defaultFileName, string? filter = null) => FileName;
        public string? PickFile() => FileName;
        public string? PickFolder() => null;
        public void OpenInExplorer(string path, bool selectFile) => throw new NotSupportedException();
        public void OpenSource(string url) => throw new NotSupportedException();
        public void OpenUninstallSettings() => SettingsOpened++;
    }

    private sealed class Client : IAiExplanationClient
    {
        public string? Prompt, ApiKey;
        public Task<string> Response = Task.FromResult(Reply);
        public Task<string> AskAsync(AppSettings settings, string? apiKey, string prompt, CancellationToken ct)
        {
            (Prompt, ApiKey) = (prompt, apiKey);
            return Response;
        }
        public Task<ConnectionTestResult> TestConnectionAsync(AppSettings settings, string? apiKey, CancellationToken ct)
            => throw new NotSupportedException();
    }

    private BatchAiViewModel Batch(AiConnectionMode mode = AiConnectionMode.ManualPrompt) =>
        new(Tree, new Dictionary<string, string>(), Notes, _client, _secrets, _shell,
            new() { AiMode = mode, AiExplanationLevel = AiExplanationLevel.IncludeFileNames, OpenAiModel = "model-a", OllamaModel = "model-b" }, () => _commits++, [ProgramRule]);

    [Fact]
    public async Task ExportIsBoundedRedactedAndUsesRulesAndExistingAiToSkipExplainedItems()
    {
        Directory.CreateDirectory(Path.Combine(Tree, "node_modules"));
        Directory.CreateDirectory(Path.Combine(Tree, "tool-1"));
        File.WriteAllText(Path.Combine(Tree, "someone@example.org"), "");
        await Notes.SaveAiRecordAsync(Doc, AtlasItemType.File, AiSourceMode.ManualPaste, "", "", "", "舊說明");
        var vm = Batch();
        Assert.Equal((6, 1500, false, false, false), (vm.MaxDepth, vm.MaxEntries, vm.IncludeHidden,
            vm.ExcludeNoiseFolders, vm.SkipAlreadyExplained));
        Assert.False(vm.CanAskAiDirect);
        await vm.ExportStructureCommand.ExecuteAsync();
        Assert.True(vm.HasExported);
        Assert.Equal(5, vm.ExportedItemCount); // 根資料夾 + 4 子項
        Assert.False(vm.WasTruncated);
        Assert.NotNull(vm.ExportSummaryText);
        Assert.Contains(ProgramRule.Text.Name, vm.ExportedPrompt);
        Assert.DoesNotContain("someone@example.org", vm.ExportedPrompt);
        Assert.DoesNotContain(Root.Replace('\\', '/'), vm.ExportedPrompt);
        Assert.DoesNotContain("不應讀取檔案內容", vm.ExportedPrompt);
        Assert.Contains("node_modules", vm.ExportedPrompt);
        _shell.FileName = Path.Combine(Root, "prompt.txt");
        vm.CopyExportedPromptCommand.Execute(null);
        vm.SaveExportedPromptCommand.Execute(null);
        Assert.Equal(vm.ExportedPrompt, _shell.Copied);
        Assert.Equal(vm.ExportedPrompt, File.ReadAllText(_shell.FileName));
        vm.MaxDepth = 0;
        vm.MaxEntries = 2000;
        Assert.Equal((1, 1500), (vm.MaxDepth, vm.MaxEntries));
        vm.SkipAlreadyExplained = true;
        await vm.ExportStructureCommand.ExecuteAsync();
        Assert.Equal(3, vm.ExportedItemCount); // 根資料夾 + node_modules + email 檔
        Assert.DoesNotContain("doc.txt", vm.ExportedPrompt);
        Assert.DoesNotContain("tool-1", vm.ExportedPrompt);
        vm.MaxDepth = 10;
        vm.MaxEntries = 0;
        Assert.Equal((8, 1), (vm.MaxDepth, vm.MaxEntries));
        vm.SkipAlreadyExplained = false;
        await vm.ExportStructureCommand.ExecuteAsync();
        Assert.True(vm.WasTruncated);
    }

    [Fact]
    public async Task FilePreviewMatchesExportIdAndOverwriteRequiresAnExplicitCommitPreservingNotes()
    {
        var note = await Notes.UpsertNoteAsync(Doc, AtlasItemType.File, "私人", ["我的標籤"]);
        var original = await Notes.SaveAiRecordAsync(Doc, AtlasItemType.File, AiSourceMode.ManualPaste, "", "", "", "舊說明");
        var vm = Batch();
        await vm.ExportStructureCommand.ExecuteAsync();
        Assert.DoesNotContain("私人", vm.ExportedPrompt);
        _shell.FileName = Path.Combine(Root, "reply.json");
        const string json = """[{"id":1,"summary":"新說明"},{"path":"absent","summary":"x"},{}]""";
        File.WriteAllText(_shell.FileName, json, System.Text.Encoding.UTF8);
        vm.LoadImportFileCommand.Execute(null);
        Assert.Equal(json, vm.ImportRawText);
        await vm.PreviewImportCommand.ExecuteAsync();
        Assert.True(vm.HasPreview);
        Assert.Equal((1, 1, 1, 0), (vm.SkippedCount, vm.UnmatchedCount, vm.InvalidCount, vm.TotalWillWriteCount));
        Assert.False(vm.CommitImportCommand.CanExecute(null));
        var refreshed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(vm.IsBusy) && !vm.IsBusy) refreshed.TrySetResult();
        };
        vm.OverwriteExistingAi = true;
        await refreshed.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal((0, 1, 1), (vm.SkippedCount, vm.ReadyOverwriteCount, vm.TotalWillWriteCount));
        Assert.Equal(BatchAiImportStatus.ReadyOverwrite, vm.PreviewItems[0].Status);
        Assert.Equal(original, await Notes.GetAiRecordByPathAsync(Doc));
        Assert.Equal(0, _commits);
        await vm.CommitImportCommand.ExecuteAsync();
        Assert.True(vm.ImportCompleted);
        Assert.Equal(1, _commits);
        Assert.False(vm.CommitImportCommand.CanExecute(null));
        var saved = await Notes.GetAiRecordByPathAsync(Doc);
        Assert.Equal(AiSourceMode.ManualPaste, saved?.SourceMode);
        Assert.Equal("新說明", saved?.ResponseText);
        var preserved = Assert.Single(await Notes.GetAllNotedItemsAsync());
        Assert.Equal(note!.UpdatedAt, preserved.UpdatedAt);
        Assert.Equal(note.NoteText, preserved.NoteText);
        Assert.Equal(note.Tags, preserved.Tags);
    }

    [Theory]
    [InlineData(AiConnectionMode.OpenAiCompatible, AiSourceMode.OpenAiCompatible, "model-a")]
    [InlineData(AiConnectionMode.Ollama, AiSourceMode.Ollama, "model-b")]
    public async Task DirectAnswerIsPreviewedOnlyAndKeepsProvenance(AiConnectionMode mode, AiSourceMode source, string model)
    {
        var vm = Batch(mode);
        vm.ExportedPrompt = "提問";
        Assert.True(vm.CanAskAiDirect);
        await vm.AskAiDirectBatchCommand.ExecuteAsync();
        Assert.Equal(mode == AiConnectionMode.Ollama ? null : Key, _client.ApiKey);
        Assert.Equal(vm.ExportedPrompt, _client.Prompt);
        Assert.Equal(Reply, vm.ImportRawText);
        Assert.Equal(1, vm.ReadyNewCount);
        Assert.Null(await Notes.GetAiRecordByPathAsync(Doc));
        Assert.Equal(0, _commits);
        await vm.CommitImportCommand.ExecuteAsync();
        var saved = await Notes.GetAiRecordByPathAsync(Doc);
        Assert.Equal(source, saved?.SourceMode);
        Assert.Equal(model, saved?.ModelName);
        Assert.False(string.IsNullOrWhiteSpace(saved?.PromptText));
        Assert.NotEqual(_client.Prompt, saved.PromptText);
        Assert.Empty(await Notes.GetAllNotedItemsAsync());
    }

    [Fact]
    public async Task EditedReplyInvalidatesPreviewAndDirectAttribution()
    {
        var vm = Batch(AiConnectionMode.Ollama);
        vm.ExportedPrompt = "問題";
        await vm.AskAiDirectBatchCommand.ExecuteAsync();
        vm.ImportRawText = "bad";
        Assert.False(vm.HasPreview);
        Assert.False(vm.CommitImportCommand.CanExecute(null));
        await vm.PreviewImportCommand.ExecuteAsync();
        Assert.NotNull(vm.ErrorMessage);
        vm.ImportRawText = Reply.Replace("範例", "人工");
        await vm.PreviewImportCommand.ExecuteAsync();
        await vm.CommitImportCommand.ExecuteAsync();
        Assert.Equal(AiSourceMode.ManualPaste, (await Notes.GetAiRecordByPathAsync(Doc))?.SourceMode);
    }

    [Fact]
    public async Task KeyIsBlockedAcrossClipboardFilesDirectRequestResponsePreviewAndCommit()
    {
        var vm = Batch(AiConnectionMode.Ollama);
        _shell.FileName = Path.Combine(Root, "test.txt");
        vm.ExportedPrompt = "test " + Key;
        vm.CopyExportedPromptCommand.Execute(null);
        Assert.Null(_shell.Copied);
        vm.SaveExportedPromptCommand.Execute(null);
        Assert.False(File.Exists(_shell.FileName));
        await vm.AskAiDirectBatchCommand.ExecuteAsync();
        Assert.Null(_client.Prompt);
        vm.ExportedPrompt = "問題";
        _client.Response = Task.FromResult(Reply + Key);
        await vm.AskAiDirectBatchCommand.ExecuteAsync();
        Assert.Empty(vm.ImportRawText);
        File.WriteAllText(_shell.FileName, Reply + Key);
        vm.LoadImportFileCommand.Execute(null);
        Assert.Empty(vm.ImportRawText);
        vm.ImportRawText = Reply + Key;
        await vm.PreviewImportCommand.ExecuteAsync();
        Assert.NotNull(vm.ErrorMessage);
        Assert.DoesNotContain(Key, vm.ErrorMessage);
        Assert.False(vm.CommitImportCommand.CanExecute(null));
        vm.ImportRawText = Reply;
        await vm.PreviewImportCommand.ExecuteAsync();
        vm.ExportedPrompt = Key;
        await vm.CommitImportCommand.ExecuteAsync();
        Assert.Null(await Notes.GetAiRecordByPathAsync(Doc));
        Assert.Equal(0, _commits);
    }

    [Fact]
    public async Task PendingDirectResponseCannotReplaceDraftAfterClose()
    {
        var vm = Batch(AiConnectionMode.OpenAiCompatible);
        vm.ExportedPrompt = "問題";
        var reply = new TaskCompletionSource<string>();
        _client.Response = reply.Task;
        var asking = vm.AskAiDirectBatchCommand.ExecuteAsync();
        Assert.True(vm.IsAskingAiDirect && vm.IsBusy);
        Assert.False(vm.ExportStructureCommand.CanExecute(null));
        vm.CancelPending();
        reply.SetResult(Reply);
        await asking;
        Assert.Empty(vm.ImportRawText);
        Assert.False(vm.IsBusy);
        Assert.False(vm.HasPreview);
    }

    [Fact]
    public void RejectsOversizedRepliesAndOfflineFileAccess()
    {
        var vm = Batch();
        _shell.FileName = Doc;
        File.WriteAllBytes(Doc, new byte[4 * 1024 * 1024 + 1]);
        vm.LoadImportFileCommand.Execute(null);
        Assert.NotNull(vm.ErrorMessage);
        Assert.Empty(vm.ImportRawText);
        File.WriteAllText(Doc, Reply);
        var attributes = File.GetAttributes(Doc);
        File.SetAttributes(Doc, attributes | FileAttributes.Offline);
        try
        {
            vm.LoadImportFileCommand.Execute(null);
            Assert.Empty(vm.ImportRawText);
            vm.ExportedPrompt = "不可寫入";
            vm.SaveExportedPromptCommand.Execute(null);
            Assert.NotNull(vm.ErrorMessage);
        }
        finally { File.SetAttributes(Doc, attributes); }
        Assert.Equal(Reply, File.ReadAllText(Doc));
    }

    [Fact]
    public async Task FileCommandsRejectJunctionAncestors()
    {
        var link = Path.Combine(Root, "link");
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd.exe", ["/c", "mklink", "/J", link, Tree]) { RedirectStandardOutput = true, CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        try
        {
            var vm = Batch();
            _shell.FileName = Path.Combine(link, "doc.txt");
            vm.LoadImportFileCommand.Execute(null);
            Assert.Empty(vm.ImportRawText);
            vm.ExportedPrompt = "不可寫入";
            vm.SaveExportedPromptCommand.Execute(null);
            Assert.NotNull(vm.ErrorMessage);
            Assert.Equal("不應讀取檔案內容", File.ReadAllText(Doc));
        }
        finally { Directory.Delete(link); }
    }

    private sealed class Recycler : IRecycleBinExecutor
    {
        public int Calls;
        public DriveRecycleSupport Support = DriveRecycleSupport.Fixed;
        public RecycleExecutionStatus Status = RecycleExecutionStatus.Succeeded;
        public Action<string>? Moved;
        public string? ErrorCode;
        public DriveRecycleSupport CheckDriveSupport(string normalizedPath) => Support;
        public RecycleExecutionResult MoveToRecycleBin(string normalizedPath, AtlasItemType itemType, FolderIdentity? expectedIdentity = null)
        {
            Calls++;
            if (Status == RecycleExecutionStatus.Succeeded) Moved?.Invoke(normalizedPath);
            return new(Status, null, ErrorCode, "測試結果");
        }
    }

    private readonly Recycler _recycler = new();
    private readonly Dictionary<string, string> _folders = new()
    {
        ["UserProfile"] = "D:/Users/demo",
        ["Windows"] = "C:/Windows"
    };

    private static AtlasItemSnapshot Folder(string path, uint attributes = 0x10) =>
        new(path, WindowsPathHelper.DisplayName(path), AtlasItemType.Folder, BrowseZone.PersonalClutter,
            new(attributes), new(path, SafetyLight.Red, "REQUIRED_PROGRAM", ProgramRule), null, null, false);

    [Fact]
    public async Task ConfirmationShowsPersonalNoteTagsAndAllWarningsAndExecutesOnlyOnce()
    {
        const string path = "D:/Users/demo/OneDrive/tool-1";
        var note = await Notes.UpsertNoteAsync(path, AtlasItemType.Folder, "保留", ["重要"]);
        var snapshot = Folder(path) with { Note = note };
        var service = new SafeRecycleService(Notes, _folders, _recycler);
        var completed = 0;
        var vm = new RecycleConfirmViewModel(snapshot, service.Evaluate(snapshot), service, _shell, () => completed++);
        Assert.True(vm.HasUserNote);
        Assert.Equal(note!.NoteText, vm.UserNoteText);
        Assert.Equal(note.Tags, vm.UserTags);
        Assert.True(vm.IsRedWarning && vm.IsProgramBody && vm.IsCloudSynced);
        Assert.Equal(SafetyLight.Red, vm.SafetyLight);
        Assert.Equal(ProgramRule.Text.Name, vm.RuleName);
        Assert.Equal(ProgramRule.Text.IfDeleted, vm.IfDeleted);
        Assert.Equal(path, vm.NormalizedPath);
        Assert.Equal(snapshot.DisplayName, vm.DisplayName);
        Assert.True(vm.IsFolder);
        vm.OpenUninstallCommand.Execute(null);
        Assert.Equal(1, _shell.SettingsOpened);
        Assert.Equal(0, _recycler.Calls);
        await vm.ConfirmRecycleCommand.ExecuteAsync();
        Assert.True(vm.Succeeded);
        Assert.False(vm.IsBusy);
        Assert.Equal(RecycleExecutionStatus.Succeeded, vm.Result?.Status);
        Assert.False(vm.ConfirmRecycleCommand.CanExecute(null));
        await vm.ConfirmRecycleCommand.ExecuteAsync();
        Assert.Equal((1, 1), (_recycler.Calls, completed));
    }

    [Theory]
    [InlineData(RecycleExecutionStatus.CannotRecycleAborted)]
    [InlineData(RecycleExecutionStatus.Failed)]
    [InlineData(RecycleExecutionStatus.UserCancelled)]
    public async Task RecycleFailureKeepsDialogOpenAndReportsOutcome(RecycleExecutionStatus status)
    {
        var snapshot = Folder("D:/tool-1");
        var service = new SafeRecycleService(Notes, _folders, _recycler);
        _recycler.Status = status;
        var completed = 0;
        var vm = new RecycleConfirmViewModel(snapshot, service.Evaluate(snapshot), service, _shell, () => completed++);
        await vm.ConfirmRecycleCommand.ExecuteAsync();
        Assert.Equal(status, vm.Result?.Status);
        Assert.False(string.IsNullOrWhiteSpace(vm.ErrorMessage));
        Assert.False(vm.Succeeded);
        Assert.True(vm.ConfirmRecycleCommand.CanExecute(null));
        Assert.Equal(0, completed);
    }

    [Fact]
    public async Task ReplacedFileSinceConfirmationAbortsAndLeavesReplacementIntact()
    {
        var executor = new Win32RecycleBinExecutor(forceCannotRecycle: true);
        var service = new SafeRecycleService(Notes, _folders, executor);
        var snapshot = Folder(Doc, 0) with { ItemType = AtlasItemType.File };
        var vm = new RecycleConfirmViewModel(snapshot, service.Evaluate(snapshot), service, _shell, () => _commits++);
        File.Move(Doc, Path.Combine(Tree, "original.txt"));
        File.WriteAllText(Doc, "replacement");
        await vm.ConfirmRecycleCommand.ExecuteAsync();
        Assert.Equal("replacement", File.ReadAllText(Doc));
        Assert.Equal("IDENTITY_MISMATCH", vm.Result?.ErrorCode);
        Assert.Null(executor.PreDeleteHResult);
        Assert.Equal(0, _commits);
        var log = Assert.Single(await Notes.GetRecentOperationLogsAsync());
        Assert.Equal(OperationLogStatus.Aborted, log.Status);
        Assert.Equal(vm.Result?.ErrorCode, log.ErrorCode);
    }

    [Fact]
    public async Task UnconfirmedRecycleOutcomeDisablesRepeatExecution()
    {
        _recycler.Status = RecycleExecutionStatus.Failed;
        _recycler.ErrorCode = "RECYCLE_ITEM_NOT_CONFIRMED";
        var service = new SafeRecycleService(Notes, _folders, _recycler);
        var snapshot = Folder("D:/tool-1");
        var vm = new RecycleConfirmViewModel(snapshot, service.Evaluate(snapshot), service, _shell, () => _commits++);
        await vm.ConfirmRecycleCommand.ExecuteAsync();
        Assert.False(vm.Succeeded);
        Assert.False(vm.ConfirmRecycleCommand.CanExecute(null));
        await vm.ConfirmRecycleCommand.ExecuteAsync();
        Assert.Equal((1, 0), (_recycler.Calls, _commits));
    }

    private MainViewModel Main(bool useDefaultService = false) =>
        new(new FolderBrowserService(Notes, _folders, [ProgramRule], new([], _folders)), Notes, _shell, _folders,
            new JsonSettingsStore(Path.Combine(Root, "settings.json")), _secrets, client: _client,
            recycleService: useDefaultService ? null : new SafeRecycleService(Notes, _folders, _recycler));

    [Fact]
    public async Task MainOpensBatchForCurrentOrSelectedFolderAndRefreshesSelectionAndInspector()
    {
        Directory.CreateDirectory(Path.Combine(Tree, "tool-2"));
        var main = Main();
        BatchAiViewModel? dialog = null;
        main.BatchAiRequested += (_, vm) => dialog = vm;
        Assert.False(main.CanOpenBatchAi);
        await main.NavigateAsync(Tree);
        Assert.True(main.CanOpenBatchAi);
        main.SelectedEntry = main.Entries.Single(e => e.CanEnter);
        Assert.True(main.CanOpenBatchAiForSelectedFolder);
        main.OpenBatchAiCommand.Execute("selected");
        Assert.Equal(main.SelectedEntry.Path, dialog?.TargetFolderPath);
        main.SelectedEntry = main.Entries.Single(e => !e.IsFolder);
        Assert.False(main.CanOpenBatchAiForSelectedFolder);
        main.OpenBatchAiCommand.Execute(null);
        Assert.NotNull(dialog);
        Assert.Equal(main.CurrentPath, dialog.TargetFolderPath);
        await dialog.ExportStructureCommand.ExecuteAsync();
        Assert.Contains(ProgramRule.Text.Name, dialog.ExportedPrompt);
        dialog.ImportRawText = Reply;
        await dialog.PreviewImportCommand.ExecuteAsync();
        await dialog.CommitImportCommand.ExecuteAsync();
        await main.PendingRefresh;
        Assert.Equal("範例說明", main.SelectedEntry?.AiSummaryLine);
        Assert.Equal("範例說明", main.Inspector.AiResponseText);
        Assert.Empty(await Notes.GetAllNotedItemsAsync());
    }

    [Fact]
    public async Task MainDefaultServiceBlocksProtectedRootsAndLinksBeforeConfirmation()
    {
        var main = Main(useDefaultService: true);
        var requests = 0;
        main.RecycleRequested += (_, _) => requests++;
        Assert.Null(main.SelectedRecyclePreflight);
        foreach (var (snapshot, reason) in new[]
        {
            (Folder("C:/Windows"), RecycleBlockReason.HardProtectedRoot),
            (Folder(Notes.DataDirectory), RecycleBlockReason.HardProtectedRoot),
            (Folder("D:/link", 0x410), RecycleBlockReason.ReparsePoint)
        })
        {
            main.SelectedEntry = new(snapshot);
            Assert.Equal(reason, main.SelectedRecyclePreflight?.BlockReason);
            Assert.False(string.IsNullOrWhiteSpace(main.SelectedRecycleBlockMessage));
            Assert.False(main.CanRequestRecycle);
            Assert.False(main.RequestRecycleCommand.CanExecute(null));
            await main.RequestRecycleCommand.ExecuteAsync();
        }
        main.SelectedEntry = null;
        Assert.Null(main.SelectedRecycleBlockMessage);
        Assert.Null(main.SelectedRecyclePreflight);
        Assert.Equal(0, requests);
    }

    [Fact]
    public void MainAlsoProtectsNotesWhenInjectedRecyclerLogsElsewhere()
    {
        var other = new SqliteNoteRepository(Path.Combine(Root, "logs", "other.db"));
        var main = new MainViewModel(new FolderBrowserService(Notes, _folders, [], new([], _folders)),
            Notes, _shell, _folders, new JsonSettingsStore(Path.Combine(Root, "settings.json")), _secrets,
            recycleService: new SafeRecycleService(other, _folders, _recycler));
        foreach (var data in new[] { Notes.DataDirectory, other.DataDirectory })
        {
            main.SelectedEntry = new(Folder(data));
            Assert.Equal(RecycleBlockReason.HardProtectedRoot, main.SelectedRecyclePreflight?.BlockReason);
            Assert.False(main.CanRequestRecycle);
        }
    }

    [Fact]
    public async Task MainRechecksRecycleEligibilityWhenDriveChanges()
    {
        var main = Main();
        main.SelectedEntry = new(Folder("D:/tool-2"));
        Assert.True(main.CanRequestRecycle);
        _recycler.Support = DriveRecycleSupport.NonRecyclable;
        var requests = 0;
        main.RecycleRequested += (_, _) => requests++;
        await main.RequestRecycleCommand.ExecuteAsync();
        Assert.Equal(0, requests);
        Assert.False(main.CanRequestRecycle);
        Assert.Equal(RecycleBlockReason.NonRecyclableDrive, main.SelectedRecyclePreflight?.BlockReason);
        Assert.NotNull(main.ErrorMessage);
    }

    [Fact]
    public async Task MainFlushesBeforeConfirmationAndRefreshesAfterSingleRecycle()
    {
        var main = Main();
        await main.NavigateAsync(Tree);
        main.SelectedEntry = Assert.Single(main.Entries);
        main.Inspector.NoteText = "最新草稿";
        main.Inspector.AddTagCommand.Execute("待處理");
        Assert.True(main.Inspector.HasPendingChanges);
        RecycleConfirmViewModel? dialog = null;
        main.RecycleRequested += (_, vm) => dialog = vm;
        _recycler.Moved = path => File.Move(path, Path.Combine(Root, "simulated-bin.txt"));
        await main.RequestRecycleCommand.ExecuteAsync();
        Assert.NotNull(dialog);
        Assert.False(main.Inspector.HasPendingChanges);
        Assert.Equal("最新草稿", dialog.UserNoteText);
        Assert.Equal("待處理", Assert.Single(dialog.UserTags));
        Assert.Equal(dialog.UserNoteText, (await Notes.GetNoteByPathAsync(Doc))?.NoteText);
        Assert.Equal(0, _recycler.Calls);
        Assert.Empty(await Notes.GetRecentOperationLogsAsync());
        await dialog.ConfirmRecycleCommand.ExecuteAsync();
        await main.PendingRefresh;
        Assert.Equal(1, _recycler.Calls);
        Assert.Empty(main.Entries);
        Assert.Null(main.SelectedEntry);
        Assert.True(Assert.Single(await Notes.GetRecentOperationLogsAsync()).HadUserNote);
        await main.ShowMissingNotesCommand.ExecuteAsync();
        Assert.Equal("最新草稿", Assert.Single(main.Entries).NoteText);
        Assert.Single(main.TagFilters);
    }

    [Fact]
    public async Task FailedNoteSavePreventsConfirmationAndKeepsPendingDraft()
    {
        using var db = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Database};Pooling=False");
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "CREATE TRIGGER fail_save BEFORE INSERT ON user_notes BEGIN SELECT RAISE(FAIL,'test'); END;";
        cmd.ExecuteNonQuery();
        var main = Main();
        await main.NavigateAsync(Tree);
        main.SelectedEntry = Assert.Single(main.Entries);
        main.Inspector.NoteText = "尚未存檔";
        var requests = 0;
        main.RecycleRequested += (_, _) => requests++;
        await main.RequestRecycleCommand.ExecuteAsync();
        Assert.True(main.Inspector.HasSaveError);
        Assert.True(main.Inspector.HasPendingChanges);
        Assert.Equal(0, requests);
        Assert.Equal(0, _recycler.Calls);
    }

    [Fact]
    public async Task ReExportKeepsTheDraftButDoesNotReassignItsIdsToDifferentFiles()
    {
        var vm = Batch();
        await vm.ExportStructureCommand.ExecuteAsync();
        const string draft = """[{"id":1,"summary":"舊項目的說明"}]""";
        vm.ImportRawText = draft;
        await vm.PreviewImportCommand.ExecuteAsync();
        Assert.Equal(1, vm.TotalWillWriteCount);
        File.Move(Doc, Path.Combine(Tree, "replacement.txt"));
        await vm.ExportStructureCommand.ExecuteAsync();
        Assert.Equal(draft, vm.ImportRawText);
        Assert.False(vm.CommitImportCommand.CanExecute(null));
        await vm.PreviewImportCommand.ExecuteAsync();
        Assert.Equal(0, vm.TotalWillWriteCount);
        Assert.Equal(1, vm.UnmatchedCount);
    }

    [Fact]
    public async Task DirectRequestsRejectSavedKeyInServiceSettingsAndClientErrors()
    {
        var vm = new BatchAiViewModel(Tree, _folders, Notes, _client, _secrets, _shell,
            new() { AiMode = AiConnectionMode.Ollama, OllamaModel = "model-" + Key }, () => _commits++);
        vm.ExportedPrompt = "提問";
        await vm.AskAiDirectBatchCommand.ExecuteAsync();
        Assert.Null(_client.Prompt);
        Assert.NotNull(vm.ErrorMessage);
        Assert.DoesNotContain(Key, vm.ErrorMessage);

        vm = Batch(AiConnectionMode.OpenAiCompatible);
        vm.ExportedPrompt = "提問";
        _client.Response = Task.FromException<string>(new AiExplanationException("failure: " + Key));
        await vm.AskAiDirectBatchCommand.ExecuteAsync();
        Assert.NotNull(vm.ErrorMessage);
        Assert.DoesNotContain(Key, vm.ErrorMessage);
    }
}
