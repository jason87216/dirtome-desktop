using FolderAtlas.Core.Ai;
using FolderAtlas.Core.Settings;
using FolderAtlas.Core.Storage;
using SourceMode = FolderAtlas.Core.Storage.AiSourceMode;

namespace FolderAtlas.App.ViewModels;

public sealed partial class InspectorViewModel
{
    private enum AiAction { Paste, Ask, Delete }
    private readonly IAiRecordRepository? _aiRecords;
    private readonly DeidentifiedPromptBuilder _prompts;
    private readonly IAiExplanationClient _client;
    private readonly ISecretStore _secrets;
    private AppSettings _settings;
    private CancellationTokenSource? _aiRequest;
    private bool _panelOpen;
    private string _prompt = "", _paste = "";
    private string? _aiError, _aiStatus;

    public AiRecord? AiRecord => Entry?.AiRecord;
    public bool HasAiRecord => AiRecord != null;
    public string AiResponseText => AiRecord?.ResponseText ?? "";
    public string AiSourceMode => AiRecord?.SourceMode.ToString() ?? "";
    public string AiProviderLabel => AiRecord?.ProviderLabel ?? "";
    public string AiModelName => AiRecord?.ModelName ?? "";
    public DateTimeOffset? AiUpdatedAt => AiRecord?.UpdatedAt;
    public bool CanAskAi => HasSelection && !_locked;
    public AiConnectionMode CurrentAiMode => _settings.AiMode;
    public bool IsDirectAiMode => CurrentAiMode != AiConnectionMode.ManualPrompt;
    public bool CanAskAiDirect => CanAskAi && IsDirectAiMode && !IsAiBusy && !string.IsNullOrWhiteSpace(AiPromptDraft);
    public bool IsAiBusy => _aiRequest != null;
    public bool IsAiPanelOpen { get => _panelOpen; private set => Set(ref _panelOpen, value); }
    public string AiPromptDraft
    {
        get => _prompt;
        set { if (Set(ref _prompt, value ?? "")) RefreshAiCommands(); }
    }
    public string AiPasteDraft
    {
        get => _paste;
        set { if (Set(ref _paste, value ?? "")) SaveManualAiResponseCommand.Refresh(); }
    }
    public string? AiErrorMessage { get => _aiError; private set => Set(ref _aiError, value); }
    public string? AiStatusMessage { get => _aiStatus; private set => Set(ref _aiStatus, value); }

    public AsyncRelayCommand PrepareAiPromptCommand { get; }
    public RelayCommand CloseAiPanelCommand { get; }
    public RelayCommand CopyAiPromptCommand { get; }
    public AsyncRelayCommand SaveManualAiResponseCommand { get; }
    public AsyncRelayCommand AskAiDirectCommand { get; }
    public AsyncRelayCommand DeleteAiRecordCommand { get; }

    internal void UpdateSettings(AppSettings settings)
    {
        _aiRequest?.Cancel();
        _settings = settings;
        Changed(nameof(CurrentAiMode));
        Changed(nameof(IsDirectAiMode));
        RefreshAiCommands();
    }

    private void RefreshAiCommands()
    {
        Changed(nameof(CanAskAi));
        Changed(nameof(CanAskAiDirect));
        Changed(nameof(IsAiBusy));
        PrepareAiPromptCommand.Refresh();
        CopyAiPromptCommand.Refresh();
        SaveManualAiResponseCommand.Refresh();
        AskAiDirectCommand.Refresh();
        DeleteAiRecordCommand.Refresh();
    }

    private void ClosePanel()
    {
        _aiRequest?.Cancel();
        IsAiPanelOpen = false;
        AiPromptDraft = AiPasteDraft = "";
        AiStatusMessage = AiErrorMessage = null;
    }

    private void AiFailed(Exception ex) => AiErrorMessage = ex is AiExplanationException
        ? ex.Message : "無法完成 AI 操作，請確認設定或稍後再試。";

    private async Task RunAiAsync(Func<AtlasEntryViewModel, CancellationToken, Task> work)
    {
        if (!CanAskAi || Entry == null || IsAiBusy) return;
        using var request = new CancellationTokenSource();
        _aiRequest = request;
        AiStatusMessage = AiErrorMessage = null;
        RefreshAiCommands();
        try { await work(Entry, request.Token); }
        catch (Exception) when (request.IsCancellationRequested) { }
        finally
        {
            _aiRequest = null;
            RefreshAiCommands();
        }
    }

    private Task PrepareAsync() => RunAiAsync(async (entry, token) =>
    {
        IsAiPanelOpen = true;
        var snapshot = entry.Snapshot;
        var prompt = await Task.Run(() => _prompts.Build(snapshot), token);
        if (!token.IsCancellationRequested) AiPromptDraft = prompt;
    });

    private Task UpdateAiAsync(AiAction action) => RunAiAsync(async (entry, token) =>
    {
        if (_aiRecords == null) throw new AiExplanationException("無法使用 AI 紀錄。");
        var prompt = AiPromptDraft;
        var answer = AiPasteDraft;
        var source = SourceMode.ManualPaste;
        var provider = "手動貼上";
        var model = "";
        if (action == AiAction.Ask)
        {
            var settings = _settings;
            var openAi = settings.AiMode == AiConnectionMode.OpenAiCompatible;
            source = openAi ? SourceMode.OpenAiCompatible : SourceMode.Ollama;
            provider = openAi ? "OpenAI 相容服務" : "Ollama";
            model = openAi ? settings.OpenAiModel : settings.OllamaModel;
            var key = openAi ? _secrets.GetSecret(ISecretStore.OpenAiApiKey) : null;
            if (!string.IsNullOrEmpty(key) && prompt.Contains(key))
                throw new AiExplanationException("提問包含金鑰，已停止傳送。");
            answer = await _client.AskAsync(settings, key, prompt, token);
            if (!string.IsNullOrEmpty(key) && answer.Contains(key))
                throw new AiExplanationException("內容包含金鑰，已停止儲存。");
        }
        else if (action == AiAction.Paste)
        {
            string? savedKey = null;
            try { savedKey = _secrets.GetSecret(ISecretStore.OpenAiApiKey)?.Trim(); }
            catch (Exception) { }
            if (!string.IsNullOrEmpty(savedKey) && (prompt.Contains(savedKey) || answer.Contains(savedKey)))
                throw new AiExplanationException("內容包含金鑰，已停止儲存。");
        }

        // FlushAsync also takes this lock before a refresh, rebind or shutdown.
        await _writer.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            AiRecord? record = null;
            if (action == AiAction.Delete) await _aiRecords.DeleteAiRecordAsync(entry.Path);
            else record = await _aiRecords.SaveAiRecordAsync(entry.Path, entry.ItemType, source,
                provider, model, prompt, answer.Trim());
            entry.SetAiRecord(record);
            if (Entry != entry) return;
            Changed(nameof(AiRecord));
            Changed(nameof(HasAiRecord));
            Changed(nameof(AiResponseText));
            Changed(nameof(AiSourceMode));
            Changed(nameof(AiProviderLabel));
            Changed(nameof(AiModelName));
            Changed(nameof(AiUpdatedAt));
            if (action == AiAction.Paste && AiPasteDraft == answer) AiPasteDraft = "";
            AiStatusMessage = record == null ? "已移除 AI 說明。" : "已儲存 AI 說明。";
        }
        finally { _writer.Release(); }
    });
}
