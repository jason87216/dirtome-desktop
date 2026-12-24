using DirTome.Core.Ai;
using DirTome.Core.Rules;
using DirTome.Core.Settings;
using DirTome.Core.Storage;
using SourceMode = DirTome.Core.Storage.AiSourceMode;

namespace DirTome.App.ViewModels;

public sealed partial class InspectorViewModel
{
    private enum AiAction { Paste, Ask, Delete }
    private readonly IAiRecordRepository? _aiRecords;
    private readonly DeidentifiedPromptBuilder _prompts;
    private readonly IAiExplanationClient _client;
    private readonly ISecretStore _secrets;
    private AppSettings _settings;
    private CancellationTokenSource? _aiRequest;
    private CancellationTokenSource? _previewRequest;
    private string? _draftBeforePreview;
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
    public bool CanChoosePurposeSource => !string.IsNullOrEmpty(RuleName) && HasAiRecord;
    public bool PreferAiPurpose
    {
        get => Entry?.PreferAiPurpose == true;
        set { if (value != PreferAiPurpose) _ = SetAiDisplayPreferencesAsync(value, PreferAiLight); }
    }
    public SafetyLight? AiSuggestedLight => AiRecord?.SuggestedLight;
    public bool CanChooseLightSource => CurrentExplanationLevel == AiExplanationLevel.ReadFilePreview
        && Entry is { IsFolder: true } && AiSuggestedLight.HasValue;
    public bool PreferAiLight
    {
        get => CanChooseLightSource && Entry?.PreferAiLight == true;
        set
        {
            if (!CanChooseLightSource) { Changed(); return; }
            if (value != PreferAiLight) _ = SetAiDisplayPreferencesAsync(PreferAiPurpose, value);
        }
    }
    public bool IsUsingAiLight => Entry?.IsUsingAiLight == true;
    public SafetyLight EffectiveSafetyLight => Entry?.EffectiveSafetyLight ?? SafetyLight;
    public bool CanAskAi => HasSelection && !_locked;
    public AiConnectionMode CurrentAiMode => _settings.AiMode;
    public bool IsDirectAiMode => CurrentAiMode is AiConnectionMode.LocalAgent or AiConnectionMode.Ollama or AiConnectionMode.OpenAiCompatible;
    public AiExplanationLevel CurrentExplanationLevel => _settings.AiExplanationLevel;
    public int ConfiguredPreviewLines => _settings.FilePreviewLineCount;
    public bool IsFileSelection => Entry?.ItemType == AtlasItemType.File;
    public bool CanIncludeFilePreview => IsFileSelection
        && CurrentExplanationLevel == AiExplanationLevel.ReadFilePreview
        && Entry is { IsMissing: false, IsReparsePoint: false, IsCloudPlaceholder: false };
    public bool IncludeFilePreview
    {
        get => _draftBeforePreview != null;
        set => _ = SetIncludeFilePreviewAsync(value);
    }
    public string? FilePreviewRestrictionNotice => !IsFileSelection || CanIncludeFilePreview ? null : Entry switch
    {
        { IsMissing: true } => "找不到這個檔案。",
        { IsReparsePoint: true } or { IsCloudPlaceholder: true } => "連結或僅限雲端的檔案不讀取內容。",
        _ => "目前設定為不讀取檔案內容。若想查看純文字開頭幾行，請到「程式設定」切換為第 3 層。"
    };
    public bool CanAskAiDirect => CanAskAi && IsDirectAiMode && !IsAiBusy && !string.IsNullOrWhiteSpace(AiPromptDraft);
    public bool IsAiBusy => _aiRequest != null || _previewRequest != null;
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

    public async Task SetIncludeFilePreviewAsync(bool include)
    {
        if (!include)
        {
            ResetFilePreview();
            return;
        }
        if (IncludeFilePreview) return;
        if (!IsAiPanelOpen || !CanAskAi || IsAiBusy || !CanIncludeFilePreview || Entry == null)
        {
            Changed(nameof(IncludeFilePreview));
            return;
        }

        var snapshot = Entry.Snapshot;
        var lines = ConfiguredPreviewLines;
        using var request = new CancellationTokenSource();
        _previewRequest = request;
        _draftBeforePreview = AiPromptDraft;
        AiStatusMessage = AiErrorMessage = null;
        Changed(nameof(IncludeFilePreview));
        RefreshAiCommands();
        try
        {
            var (prompt, error) = await Task.Run(() =>
            {
                var key = _secrets.GetSecret(ISecretStore.OpenAiApiKey)?.Trim();
                request.Token.ThrowIfCancellationRequested();
                var text = _prompts.Build(snapshot, true, lines, out var reason, key);
                return (text, reason);
            }, request.Token);
            if (request.IsCancellationRequested) return;
            if (error == null) AiPromptDraft = prompt;
            else
            {
                ResetFilePreview();
                AiErrorMessage = error;
            }
        }
        catch (Exception) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            ResetFilePreview();
            AiErrorMessage = "無法安全讀取這個檔案，請確認檔案和金鑰設定。";
        }
        finally
        {
            if (_previewRequest == request)
            {
                _previewRequest = null;
                RefreshAiCommands();
            }
        }
    }

    private void ResetFilePreview()
    {
        if (_draftBeforePreview is not { } draft) return;
        _previewRequest?.Cancel();
        _previewRequest = null;
        // Restore the original draft before allowing either manual command again.
        AiPromptDraft = draft;
        _draftBeforePreview = null;
        Changed(nameof(IncludeFilePreview));
        RefreshAiCommands();
    }

    public async Task SetAiDisplayPreferencesAsync(bool preferAiPurpose, bool preferAiLight)
    {
        if (_aiRecords == null || Entry is not { HasAiRecord: true } entry) return;
        var allowLight = CurrentExplanationLevel == AiExplanationLevel.ReadFilePreview && entry.IsFolder && entry.AiSuggestedLight.HasValue;
        var effectiveLight = allowLight && preferAiLight;
        await _writer.WaitAsync();
        try
        {
            var updated = await _aiRecords.UpdateAiDisplayPreferencesAsync(entry.Path, preferAiPurpose, effectiveLight);
            if (updated != null) entry.SetAiRecord(updated);
            if (Entry == entry) NotifyAiRecordProperties();
        }
        catch (Exception ex) { AiFailed(ex); }
        finally { _writer.Release(); }
    }

    private void NotifyAiRecordProperties()
    {
        Changed(nameof(AiRecord));
        Changed(nameof(HasAiRecord));
        Changed(nameof(AiResponseText));
        Changed(nameof(AiSourceMode));
        Changed(nameof(AiProviderLabel));
        Changed(nameof(AiModelName));
        Changed(nameof(AiUpdatedAt));
        Changed(nameof(CanChoosePurposeSource));
        Changed(nameof(PreferAiPurpose));
        Changed(nameof(AiSuggestedLight));
        Changed(nameof(CanChooseLightSource));
        Changed(nameof(PreferAiLight));
        Changed(nameof(IsUsingAiLight));
        Changed(nameof(EffectiveSafetyLight));
    }

    private void NotifyPreviewAvailability()
    {
        Changed(nameof(CanIncludeFilePreview));
        Changed(nameof(FilePreviewRestrictionNotice));
        Changed(nameof(CanChooseLightSource));
        Changed(nameof(PreferAiLight));
        Changed(nameof(IsUsingAiLight));
        Changed(nameof(EffectiveSafetyLight));
    }

    internal void UpdateSettings(AppSettings settings)
    {
        _aiRequest?.Cancel();
        ResetFilePreview();
        _settings = settings;
        Changed(nameof(CurrentAiMode));
        Changed(nameof(IsDirectAiMode));
        Changed(nameof(CurrentExplanationLevel));
        Changed(nameof(ConfiguredPreviewLines));
        NotifyPreviewAvailability();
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
        ResetFilePreview();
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
        ResetFilePreview();
        IsAiPanelOpen = true;
        var snapshot = entry.Snapshot;
        var autoPreview = IsDirectAiMode && CanIncludeFilePreview;
        var lines = ConfiguredPreviewLines;
        var askLight = CurrentExplanationLevel == AiExplanationLevel.ReadFilePreview && entry.IsFolder;
        var (basic, full, previewError) = await Task.Run(() =>
        {
            var plain = _prompts.Build(snapshot, false, 0, out _, null, askLight);
            if (!autoPreview) return (plain, plain, (string?)null);
            string? key = null;
            try { key = _secrets.GetSecret(ISecretStore.OpenAiApiKey)?.Trim(); }
            catch (Exception) { }
            token.ThrowIfCancellationRequested();
            var withExcerpt = _prompts.Build(snapshot, true, lines, out var err, key, askLight);
            return (plain, err == null ? withExcerpt : plain, err);
        }, token);
        if (token.IsCancellationRequested) return;
        if (autoPreview && previewError == null)
        {
            _draftBeforePreview = basic;
            AiPromptDraft = full;
            Changed(nameof(IncludeFilePreview));
        }
        else
        {
            AiPromptDraft = basic;
            if (autoPreview && previewError != null) AiStatusMessage = previewError;
        }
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
            // Keep the excerpt out of stored prompt history.
            var outbound = prompt;
            var withPreview = IncludeFilePreview;
            if (withPreview)
            {
                prompt = _draftBeforePreview ?? prompt;
                if (!IsDirectAiMode) ResetFilePreview();
            }
            var settings = _settings;
            var openAi = settings.AiMode == AiConnectionMode.OpenAiCompatible;
            (source, provider, model) = settings.AiMode switch
            {
                AiConnectionMode.OpenAiCompatible => (SourceMode.OpenAiCompatible, "OpenAI 相容服務", settings.OpenAiModel),
                AiConnectionMode.Ollama => (SourceMode.Ollama, "Ollama", settings.OllamaModel),
                AiConnectionMode.LocalAgent => (SourceMode.LocalAgent, "本機 AI 助理", LocalAgentAiClient.DisplayNameOf(settings.LocalAgent)),
                _ => (SourceMode.ManualPaste, "手動貼上", "")
            };
            var key = openAi || withPreview ? _secrets.GetSecret(ISecretStore.OpenAiApiKey) : null;
            if (!string.IsNullOrEmpty(key) && (outbound.Contains(key) || prompt.Contains(key)))
                throw new AiExplanationException("提問包含金鑰，已停止傳送。");
            answer = await _client.AskAsync(settings, openAi ? key : null, outbound, token);
            if (!string.IsNullOrEmpty(key) && answer.Contains(key))
                throw new AiExplanationException("內容包含金鑰，已停止儲存。");
        }
        else if (action == AiAction.Paste)
        {
            var rawDraft = prompt;
            if (IncludeFilePreview)
            {
                prompt = _draftBeforePreview ?? prompt;
                ResetFilePreview();
            }
            string? savedKey = null;
            try { savedKey = _secrets.GetSecret(ISecretStore.OpenAiApiKey)?.Trim(); }
            catch (Exception) { }
            if (!string.IsNullOrEmpty(savedKey) && (rawDraft.Contains(savedKey) || prompt.Contains(savedKey) || answer.Contains(savedKey)))
                throw new AiExplanationException("內容包含金鑰，已停止儲存。");
        }

        // FlushAsync also takes this lock before a refresh, rebind or shutdown.
        await _writer.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            AiRecord? record = null;
            if (action == AiAction.Delete) await _aiRecords.DeleteAiRecordAsync(entry.Path);
            else
            {
                var allowLight = CurrentExplanationLevel == AiExplanationLevel.ReadFilePreview && entry.IsFolder;
                var body = answer.Trim();
                SafetyLight? suggestedLight = null;
                if (allowLight)
                {
                    var extracted = AiLightParser.ExtractFromResponse(body, out suggestedLight);
                    if (extracted.Length > 0) body = extracted;
                }
                record = await _aiRecords.SaveAiRecordAsync(entry.Path, entry.ItemType, source,
                    provider, model, prompt, body, suggestedLight);
            }
            entry.SetAiRecord(record);
            if (Entry != entry) return;
            NotifyAiRecordProperties();
            if (action == AiAction.Paste && AiPasteDraft == answer) AiPasteDraft = "";
            AiStatusMessage = record == null ? "已移除 AI 說明。" : "已儲存 AI 說明。";
        }
        finally { _writer.Release(); }
    });
}
