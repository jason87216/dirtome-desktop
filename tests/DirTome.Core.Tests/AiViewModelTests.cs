using System.IO.Compression;
using DirTome.App.Services;
using DirTome.App.ViewModels;
using DirTome.Core.Ai;
using DirTome.Core.Probe;
using DirTome.Core.Services;
using DirTome.Core.Settings;
using DirTome.Core.Storage;

namespace DirTome.Core.Tests;

public class AiViewModelTests : RepositoryTest
{
    private sealed class Shell : IPlatformShellService
    {
        public string? Text, Folder, Picked;
        public void CopyText(string text) => Text = text;
        public void OpenInExplorer(string path, bool selectFile) => Folder = path;
        public string? PickFile() => Picked;
        public string? PickFolder() => null;
        public void OpenSource(string url) => throw new NotSupportedException();
    }

    private sealed class Client : IAiExplanationClient
    {
        public string? Key, Prompt;
        public Task<string> Reply = Task.FromResult("直連說明");
        public Task<string> AskAsync(AppSettings settings, string? apiKey, string prompt, CancellationToken ct)
        {
            (Key, Prompt) = (apiKey, prompt);
            return Reply;
        }

        public Task<ConnectionTestResult> TestConnectionAsync(AppSettings settings, string? apiKey, CancellationToken ct)
        {
            Key = apiKey;
            return Task.FromResult(new ConnectionTestResult(true, "成功", ["demo"]));
        }
    }

    private readonly Shell _shell = new();
    private readonly Client _client = new();
    private readonly InMemorySecretStore _secrets = new();
    private string SettingsPath => Path.Combine(Root, "settings.json");

    private MainViewModel Create()
    {
        var folders = new Dictionary<string, string>();
        var browser = new FolderBrowserService(Notes, folders, [], new LocalProbeService([], folders));
        return new(browser, Notes, _shell, folders, new JsonSettingsStore(SettingsPath), _secrets, Notes, _client);
    }

    [Fact]
    public async Task ManualAndDirectUseOnlyAiRecordAndPreserveUnsavedDraft()
    {
        var main = Create();
        const string path = "D:/demo.pdf";
        await Notes.UpsertNoteAsync(path, AtlasItemType.File, "私人", ["工作"]);
        await main.InitializeAsync();
        main.SelectedEntry = Assert.Single(main.Entries);
        var vm = main.Inspector;
        var light = vm.SafetyLight;
        await vm.PrepareAiPromptCommand.ExecuteAsync();
        Assert.True(vm.IsAiPanelOpen);
        Assert.Contains("demo.pdf", vm.AiPromptDraft);
        Assert.DoesNotContain("私人", vm.AiPromptDraft);
        Assert.False(vm.CanAskAiDirect);
        vm.CopyAiPromptCommand.Execute(null);
        Assert.Equal(vm.AiPromptDraft, _shell.Text);
        vm.AiPasteDraft = "第一行\n第二行";
        await vm.SaveManualAiResponseCommand.ExecuteAsync();
        Assert.Equal("", vm.AiPasteDraft);
        Assert.Equal("ManualPaste", vm.AiSourceMode);
        Assert.Equal("第一行", main.SelectedEntry.AiSummaryLine);
        Assert.Equal(vm.AiRecord, await Notes.GetAiRecordByPathAsync(path));
        Assert.Equal("私人", vm.NoteText);
        _secrets.SetSecret(ISecretStore.OpenAiApiKey, "sample");
        main.ApplyUpdatedSettings(new() { AiMode = AiConnectionMode.OpenAiCompatible }, null);
        vm.AiPromptDraft = "使用者編輯過的提問";
        Assert.True(vm.CanAskAiDirect);
        await vm.AskAiDirectCommand.ExecuteAsync();
        Assert.Equal("sample", _client.Key);
        Assert.Equal(vm.AiPromptDraft, _client.Prompt);
        Assert.Equal("直連說明", (await Notes.GetAiRecordByPathAsync(path))?.ResponseText);
        Assert.Equal("OpenAiCompatible", vm.AiSourceMode);
        main.ApplyUpdatedSettings(new() { AiMode = AiConnectionMode.Ollama }, null);
        await vm.AskAiDirectCommand.ExecuteAsync();
        Assert.Null(_client.Key);
        Assert.Equal("Ollama", vm.AiSourceMode);
        Assert.Equal(light, vm.SafetyLight);
        Assert.Equal("私人", (await Notes.GetNoteByPathAsync(path))?.NoteText);
        vm.NoteText = "新草稿";
        await vm.DeleteAiRecordCommand.ExecuteAsync();
        Assert.False(vm.HasAiRecord);
        Assert.Null(await Notes.GetAiRecordByPathAsync(path));
        Assert.Equal("新草稿", vm.NoteText);
        Assert.Equal("工作", Assert.Single(vm.Tags));
        Assert.True(await vm.FlushAsync());
        await main.PendingRefresh;
        Assert.Equal("新草稿", (await Notes.GetNoteByPathAsync(path))?.NoteText);
    }

    [Fact]
    public async Task RefuseAccidentalKeyInSettingsPromptOrResponse()
    {
        var main = Create();
        var settings = main.CreateSettingsViewModel();
        settings.AiMode = AiConnectionMode.OpenAiCompatible;
        settings.OpenAiModel = settings.ApiKeyInput = "sample-input";
        await settings.SaveCommand.ExecuteAsync();
        Assert.False(File.Exists(SettingsPath));
        Assert.True(settings.HasUnsavedChanges);
        settings.OpenAiModel = "demo";
        await settings.SaveCommand.ExecuteAsync();
        await Notes.UpsertNoteAsync("D:/a", AtlasItemType.File, "a", []);
        await main.InitializeAsync();
        main.SelectedEntry = Assert.Single(main.Entries);
        var vm = main.Inspector;
        vm.AiPromptDraft = "sample-input";
        await vm.AskAiDirectCommand.ExecuteAsync();
        Assert.Null(_client.Prompt);
        vm.AiPromptDraft = "問題";
        _client.Reply = Task.FromResult("echo sample-input");
        await vm.AskAiDirectCommand.ExecuteAsync();
        Assert.Equal("問題", _client.Prompt);
        Assert.Contains("金鑰", vm.AiErrorMessage);
        Assert.Null(await Notes.GetAiRecordByPathAsync("D:/a"));
    }

    [Fact]
    public async Task LateResponseCannotOverwriteAnotherItem()
    {
        var main = Create();
        await Notes.UpsertNoteAsync("D:/a", AtlasItemType.File, "a", []);
        await Notes.UpsertNoteAsync("D:/b", AtlasItemType.File, "b", []);
        await main.InitializeAsync();
        main.SelectedEntry = main.Entries.First();
        main.ApplyUpdatedSettings(new() { AiMode = AiConnectionMode.Ollama }, null);
        var vm = main.Inspector;
        await vm.PrepareAiPromptCommand.ExecuteAsync();
        var pending = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _client.Reply = pending.Task;
        var ask = vm.AskAiDirectCommand.ExecuteAsync();
        Assert.True(vm.IsAiBusy);
        main.SelectedEntry = main.Entries.Last();
        pending.SetResult("過期回應");
        await ask;
        Assert.False(vm.IsAiBusy);
        Assert.False(vm.IsAiPanelOpen);
        Assert.Empty(vm.AiPromptDraft);
        Assert.Empty(await Notes.GetAiRecordsByPathsAsync(["D:/a", "D:/b"]));
    }

    [Fact]
    public async Task RuleOnlyReloadKeepsCurrentMainSettings()
    {
        var main = Create();
        main.ApplyUpdatedSettings(new() { AiMode = AiConnectionMode.Ollama, OllamaModel = "current", ShowHiddenFiles = true }, null);
        main.ApplyUpdatedSettings(null!, new([], null, 8, true, null));
        await main.PendingRefresh;
        var current = main.CreateSettingsViewModel();
        Assert.Equal(8, current.RulesRevision);
        Assert.True(current.ShowHiddenFiles);
        Assert.Equal(AiConnectionMode.Ollama, main.Inspector.CurrentAiMode);
        Assert.Equal("current", current.OllamaModel);
    }

    [Fact]
    public async Task SettingsCommandsKeepKeySeparateAndNotifyMain()
    {
        var main = Create();
        var requested = false;
        main.SettingsRequested += (_, _) => requested = true;
        main.OpenSettingsCommand.Execute(null);
        Assert.True(requested);
        var vm = main.CreateSettingsViewModel();
        Assert.False(vm.HasUnsavedChanges);
        Assert.Equal(Database, vm.DatabasePath);
        vm.OpenDataFolderCommand.Execute(null);
        Assert.Equal(Notes.DataDirectory, _shell.Folder);
        vm.AiMode = AiConnectionMode.OpenAiCompatible;
        vm.ApiKeyInput = "sample";
        await vm.TestConnectionCommand.ExecuteAsync();
        Assert.Equal("sample", _client.Key);
        Assert.True(vm.ConnectionTestSucceeded);
        Assert.False(vm.HasSavedApiKey);
        Assert.True(vm.HasUnsavedChanges);
        await vm.SaveCommand.ExecuteAsync();
        Assert.False(vm.HasUnsavedChanges);
        Assert.True(vm.HasSavedApiKey);
        Assert.Equal("sample", _secrets.GetSecret(ISecretStore.OpenAiApiKey));
        Assert.DoesNotContain("sample", File.ReadAllText(SettingsPath));
        Assert.Empty(vm.ApiKeyInput);
        Assert.Equal(vm.AiMode, main.Inspector.CurrentAiMode);
        vm.OpenAiBaseUrl = "https://another.example/v1";
        await vm.TestConnectionCommand.ExecuteAsync();
        Assert.False(vm.ConnectionTestSucceeded);
        vm.ClearApiKeyCommand.Execute(null);
        Assert.False(vm.HasSavedApiKey);
        Assert.Null(_secrets.GetSecret(ISecretStore.OpenAiApiKey));
        vm.AiMode = AiConnectionMode.Ollama;
        await vm.TestConnectionCommand.ExecuteAsync();
        Assert.Equal("demo", Assert.Single(vm.AvailableOllamaModels));
        _shell.Picked = Path.Combine(Root, "custom.json.gz");
        using (var writer = new StreamWriter(new GZipStream(File.Create(_shell.Picked), CompressionMode.Compress)))
            writer.Write("""{"schema":1,"revision":7,"rules":[]}""");
        vm.PickCustomRulesCommand.Execute(null);
        Assert.Equal(_shell.Picked, vm.CustomRulesFilePath);
        await vm.SaveCommand.ExecuteAsync();
        await main.PendingRefresh;
        Assert.True(vm.RulesLoaded);
        Assert.Equal(7, main.CreateSettingsViewModel().RulesRevision);
        Assert.Equal(_shell.Picked, new JsonSettingsStore(SettingsPath).Load().CustomRulesFilePath);
        await vm.ReloadRulesCommand.ExecuteAsync();
        await main.PendingRefresh;
        Assert.Equal(7, vm.RulesRevision);
        vm.ResetCustomRulesCommand.Execute(null);
        Assert.Null(vm.CustomRulesFilePath);
        Assert.True(vm.HasUnsavedChanges);
    }
}
