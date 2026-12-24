using DirTome.Core.Ai;
using DirTome.Core.Settings;
using DirTome.Core.Probe;
using DirTome.Core.Rules;
using DirTome.Core.Services;
using DirTome.Core.Storage;

namespace DirTome.App.ViewModels;

public sealed partial class InspectorViewModel : ObservableObject
{
    private readonly INoteRepository _notes;
    private readonly Action _saved;
    private readonly HashSet<AtlasEntryViewModel> _dirty = [];
    private readonly SemaphoreSlim _writer = new(1);
    private CancellationTokenSource? _delay;
    private string _newTag = "";
    private string _saveStatus = "";
    private bool _saveError;
    private bool _noteExpanded = true;
    private bool _detailExpanded;
    private bool _locked;

    public AtlasEntryViewModel? Entry { get; private set; }
    public bool HasSelection => Entry != null;
    public bool HasCurrentNote => Entry?.HasNote == true;
    public bool CanEdit => HasSelection && !_locked;
    public bool HasPendingChanges => _dirty.Count > 0;
    public string SaveStatus { get => _saveStatus; private set => Set(ref _saveStatus, value); }
    public bool HasSaveError { get => _saveError; private set => Set(ref _saveError, value); }
    public bool IsNoteExpanded { get => _noteExpanded; set => Set(ref _noteExpanded, value); }
    public bool IsDetailExpanded { get => _detailExpanded; set => Set(ref _detailExpanded, value); }
    public string NewTag { get => _newTag; set => Set(ref _newTag, value); }
    public IReadOnlyList<string> Tags => Entry?.Tags ?? [];
    public IReadOnlyList<string> CommonTags { get; } = ["重要", "待整理", "工作", "個人", "已備份"];
    public string NoteText
    {
        get => Entry?.NoteText ?? "";
        set { if (value != NoteText) Edit(value ?? "", Tags); }
    }

    private Rule? Rule => Entry?.Snapshot.Evaluation.PrimaryRule;
    public string? RuleId => Rule?.Id;
    public string? RuleName => Rule?.Text.Name;
    public string? Purpose => Rule?.Text.Purpose;
    public string? IfDeleted => Rule?.Text.IfDeleted;
    public string? Advice => Rule?.Text.Advice;
    public SafetyLight SafetyLight => Entry?.SafetyLight ?? SafetyLight.White;
    public string? ReasonCode => Entry?.ReasonCode;
    public string? RequiredBy => Rule?.Facts.RequiredBy;
    public string? UserData => Rule?.Facts.UserData;
    public string? Recovery => Rule?.Facts.Recovery;
    public IReadOnlyList<string> Sources => Rule?.Sources ?? [];
    public ProbeHit? ProbeHit => Entry?.ProbeHit;
    public string? ParentHint => Entry?.ParentHint;
    public string? InheritedFrom => Entry?.Snapshot.Evaluation.InheritedFrom;
    public IReadOnlyList<string> Conflicts => Entry?.Snapshot.Evaluation.Conflicts ?? [];
    public bool HasDetails => Rule != null || ProbeHit != null || ParentHint != null;
    public RelayCommand AddTagCommand { get; }
    public RelayCommand RemoveTagCommand { get; }
    public RelayCommand ToggleTagCommand { get; }
    public RelayCommand OpenSourceCommand { get; }
    public AsyncRelayCommand SaveCommand { get; }
    public AsyncRelayCommand ClearNoteCommand { get; }
    public RelayCommand CollapseNoteCommand { get; }

    internal InspectorViewModel(INoteRepository notes, Action saved, Action<string> openSource, Action<Exception> error,
        IAiRecordRepository? aiRecords = null, DeidentifiedPromptBuilder? prompts = null,
        IAiExplanationClient? client = null, ISecretStore? secrets = null, Action<string>? copy = null,
        AppSettings? settings = null)
    {
        _aiRecords = aiRecords ?? notes as IAiRecordRepository;
        _prompts = prompts ?? new(new Dictionary<string, string>());
        _client = client ?? new HttpAiExplanationClient();
        _secrets = secrets ?? new InMemorySecretStore();
        _settings = settings ?? new();
        PrepareAiPromptCommand = new(_ => PrepareAsync(), AiFailed, () => CanAskAi && !IsAiBusy);
        CloseAiPanelCommand = new(_ => ClosePanel());
        CopyAiPromptCommand = new(_ =>
        {
            try
            {
                copy!(AiPromptDraft);
                AiErrorMessage = null;
                AiStatusMessage = "已複製提問內容。";
            }
            catch (Exception) { AiErrorMessage = "無法複製，請稍後再試。"; }
        }, () => copy != null && CanAskAi && !IsAiBusy && !string.IsNullOrWhiteSpace(AiPromptDraft));
        SaveManualAiResponseCommand = new(_ => UpdateAiAsync(AiAction.Paste), AiFailed,
            () => CanAskAi && !IsAiBusy && !string.IsNullOrWhiteSpace(AiPasteDraft));
        AskAiDirectCommand = new(_ => UpdateAiAsync(AiAction.Ask), AiFailed, () => CanAskAiDirect);
        DeleteAiRecordCommand = new(_ => UpdateAiAsync(AiAction.Delete), AiFailed,
            () => CanAskAi && HasAiRecord && !IsAiBusy);
        _notes = notes;
        _saved = saved;
        SaveCommand = new(_ => FlushAsync(), error, () => CanEdit && HasPendingChanges);
        ClearNoteCommand = new(_ => ClearNoteAsync(), error, () => CanEdit && HasCurrentNote);
        CollapseNoteCommand = new(_ =>
        {
            IsNoteExpanded = false;
            if (HasPendingChanges) _ = FlushAsync();
        }, () => HasSelection);
        AddTagCommand = new(p =>
        {
            var tag = (p as string ?? NewTag).Trim();
            if (tag.Length > 0 && !Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                Edit(NoteText, [.. Tags, tag]);
            NewTag = "";
        }, () => CanEdit);
        RemoveTagCommand = new(p =>
        {
            if (p is string tag && Tags.Contains(tag, StringComparer.OrdinalIgnoreCase))
                Edit(NoteText, Tags.Where(t => !t.Equals(tag, StringComparison.OrdinalIgnoreCase)).ToArray());
        }, () => CanEdit);
        ToggleTagCommand = new(p =>
        {
            if (p is string tag)
                (Tags.Contains(tag, StringComparer.OrdinalIgnoreCase) ? RemoveTagCommand : AddTagCommand).Execute(tag);
        }, () => CanEdit);
        OpenSourceCommand = new(p =>
        {
            if (p is not string url || !Sources.Contains(url)) return;
            try { openSource(url); }
            catch (Exception ex) { error(ex); }
        });
    }

    internal void Attach(AtlasEntryViewModel? entry)
    {
        if (ReferenceEquals(entry, Entry))
        {
            ResetFilePreview();
            return;
        }
        if (HasPendingChanges) _ = FlushAsync();
        else SaveStatus = "";
        ClosePanel();
        Entry = entry;
        Changed(nameof(IsFileSelection));
        Changed(nameof(IncludeFilePreview));
        NotifyPreviewAvailability();
        var software = entry?.Zone == BrowseZone.SystemSoftware;
        _noteExpanded = !software || entry!.HasNote;
        _detailExpanded = software;
        NewTag = "";
        Changed(string.Empty);
        RefreshCommands();
    }

    internal void Lock(bool locked)
    {
        _locked = locked;
        if (locked)
        {
            _aiRequest?.Cancel();
            ResetFilePreview();
        }
        Changed(nameof(CanEdit));
        RefreshCommands();
    }

    private void RefreshCommands()
    {
        RefreshAiCommands();
        Changed(nameof(HasCurrentNote));
        AddTagCommand.Refresh();
        RemoveTagCommand.Refresh();
        ToggleTagCommand.Refresh();
        SaveCommand.Refresh();
        ClearNoteCommand.Refresh();
        CollapseNoteCommand.Refresh();
    }

    private async Task ClearNoteAsync()
    {
        if (!CanEdit || Entry is null || !HasCurrentNote) return;
        Edit("", []);
        await FlushAsync();
    }

    private void Edit(string text, IReadOnlyList<string> tags)
    {
        if (!CanEdit || Entry is null) return;
        Entry.Edit(text, tags);
        _dirty.Add(Entry);
        Changed(nameof(HasPendingChanges));
        Changed(nameof(HasCurrentNote));
        Changed(nameof(NoteText));
        Changed(nameof(Tags));
        SaveCommand.Refresh();
        ClearNoteCommand.Refresh();
        SaveStatus = "尚未儲存";
        HasSaveError = false;
        _delay?.Cancel();
        _delay = new();
        _ = SaveAfterDelayAsync(_delay);
    }

    private async Task SaveAfterDelayAsync(CancellationTokenSource delay)
    {
        try
        {
            await Task.Delay(600, delay.Token);
            if (!delay.IsCancellationRequested) await FlushAsync();
        }
        catch (OperationCanceledException) when (delay.IsCancellationRequested) { }
        finally
        {
            if (_delay == delay) _delay = null;
            delay.Dispose();
        }
    }

    public async Task<bool> FlushAsync()
    {
        _delay?.Cancel();
        await _writer.WaitAsync();
        try
        {
            if (!HasPendingChanges) return true;
            SaveStatus = "儲存中…";
            HasSaveError = false;
            while (_dirty.Count > 0)
            {
                var entry = _dirty.First();
                var revision = entry.Revision;
                var note = await _notes.UpsertNoteAsync(entry.Path, entry.ItemType, entry.NoteText, entry.Tags);
                entry.Saved(note);
                // Edits made while SQLite was writing still need their own commit.
                if (revision == entry.Revision) _dirty.Remove(entry);
            }
            SaveStatus = "已儲存";
            Changed(nameof(HasPendingChanges));
            Changed(nameof(HasCurrentNote));
            SaveCommand.Refresh();
            ClearNoteCommand.Refresh();
            _saved();
            return true;
        }
        catch (Exception ex)
        {
            SaveStatus = $"儲存失敗：{DirTome.Core.Services.UserErrorFormatter.Format(ex)}";
            HasSaveError = true;
            return false;
        }
        finally { _writer.Release(); }
    }
}
