using DirTome.Core.Ai;
using DirTome.Core.Rules;
using DirTome.Core.Settings;
using DirTome.App.Services;
using DirTome.Core.Services;
using DirTome.Core.Storage;
using DirTome.Core.Win32;
using static DirTome.Core.Win32.WindowsPathHelper;

namespace DirTome.App.ViewModels;

public enum AtlasView { Folder, AllNotes, MissingNotes, Search }

public sealed class MainViewModel : ObservableObject
{
    private readonly FolderBrowserService _browser;
    private readonly INoteRepository _notes;
    private readonly IPlatformShellService _shell;
    private readonly string? _startPath;
    private readonly string? _downloadsPath;
    private readonly HashSet<string> _builtInHotspotKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly ISettingsStore _settingsStore;
    private readonly ISecretStore _secrets;
    private readonly IAiExplanationClient _client;
    private readonly IAiRecordRepository? _aiRecords;
    private readonly IReadOnlyDictionary<string, string> _folders;
    private readonly SafeRecycleService? _recycle;
    private AppSettings _settings;
    private AtlasEntryViewModel[] _loadedEntries = [];
    private EntrySortField _sortField = EntrySortField.Name;
    private bool _sortDescending;
    private AtlasEntryViewModel? _selected;
    private string _search = "";
    private string? _tag;
    private string? _error;
    private bool _busy;
    private AtlasView _baseView = AtlasView.AllNotes;
    private CancellationTokenSource? _load;
    private int _tagVersion;
    internal Task PendingRefresh { get; private set; } = Task.CompletedTask;

    private void TrackPending(Task next)
    {
        var previous = PendingRefresh;
        PendingRefresh = previous.IsCompleted ? next : Task.WhenAll(previous, next);
    }
    private IReadOnlyList<TagCount> _counts = [];

    public IReadOnlyList<HotspotItemViewModel> Hotspots { get; }
    public IReadOnlyList<HotspotItemViewModel> PersonalHotspots { get; }
    public IReadOnlyList<HotspotItemViewModel> SoftwareHotspots { get; }
    public IReadOnlyList<HotspotItemViewModel> PinnedHotspots { get; private set; } = [];
    public IReadOnlyList<BreadcrumbItemViewModel> Breadcrumbs { get; private set; } = [];
    public IReadOnlyList<AtlasEntryViewModel> Entries { get; private set; } = [];
    public IReadOnlyList<TagFilterItemViewModel> TagFilters { get; private set; } = [];
    public InspectorViewModel Inspector { get; }
    public string? CurrentPath { get; private set; }
    public BrowseZone Zone { get; private set; }
    public AtlasView CurrentView { get; private set; } = AtlasView.AllNotes;
    public bool IsBusy { get => _busy; private set => Set(ref _busy, value); }
    public string? ErrorMessage { get => _error; private set => Set(ref _error, value); }
    public bool HasFilters => !string.IsNullOrWhiteSpace(_search) || _tag != null;
    public string? SelectedTag => _tag;
    public EntrySortField SortField
    {
        get => _sortField;
        set
        {
            if (!Set(ref _sortField, value)) return;
            ApplyEntriesView();
        }
    }
    public bool SortDescending
    {
        get => _sortDescending;
        set
        {
            if (!Set(ref _sortDescending, value)) return;
            ApplyEntriesView();
        }
    }
    public bool ShowHiddenFiles
    {
        get => _settings.ShowHiddenFiles;
        set
        {
            if (_settings.ShowHiddenFiles == value) return;
            SaveSettingsQuietly(_settings with { ShowHiddenFiles = value });
            Changed(nameof(ShowHiddenFiles));
            ApplyEntriesView();
        }
    }
    public int HiddenItemCount => CurrentView == AtlasView.Folder && !ShowHiddenFiles
        ? _loadedEntries.Count(e => e.IsHidden) : 0;
    public bool IsCurrentFolderPinned => CurrentView == AtlasView.Folder && CurrentPath != null
        && _settings.PinnedFolders.Any(p => p.Equals(CurrentPath, StringComparison.OrdinalIgnoreCase));
    public bool CanPinCurrentFolder => CurrentView == AtlasView.Folder && CurrentPath != null
        && !_builtInHotspotKeys.Contains(PathKey(CurrentPath));
    public string SearchText
    {
        get => _search;
        set
        {
            if (!Set(ref _search, value ?? "")) return;
            Changed(nameof(HasFilters));
            _ = LoadAsync(_baseView, CurrentPath, debounce: true);
        }
    }

    public AtlasEntryViewModel? SelectedEntry
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value)) return;
            Inspector.Attach(value);
            EvaluateSelection();
            RefreshCommands();
        }
    }

    public AsyncRelayCommand NavigateInputCommand { get; }
    public AsyncRelayCommand PickFolderCommand { get; }
    public AsyncRelayCommand ShowAllNotesCommand { get; }
    public AsyncRelayCommand ShowMissingNotesCommand { get; }
    public AsyncRelayCommand EnterCommand { get; }
    public AsyncRelayCommand UpCommand { get; }
    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand ClearFiltersCommand { get; }
    public AsyncRelayCommand ClearTagCommand { get; }
    public AsyncRelayCommand RebindCommand { get; }
    public AsyncRelayCommand SaveCommand => Inspector.SaveCommand;
    public RelayCommand OpenInExplorerCommand { get; }
    public RelayCommand SetSortFieldCommand { get; }
    public RelayCommand ToggleSortDirectionCommand { get; }
    public RelayCommand ToggleHiddenFilesCommand { get; }
    public RelayCommand TogglePinCurrentFolderCommand { get; }
    public AsyncRelayCommand AddPinnedFolderCommand { get; }
    public RelayCommand UnpinFolderCommand { get; }

    public RelayCommand OpenSettingsCommand { get; }
    public event EventHandler? SettingsRequested;

    public bool CanOpenBatchAi => CurrentView == AtlasView.Folder && CurrentPath != null && !IsBusy;
    public bool CanOpenBatchAiForSelectedFolder => SelectedEntry is { CanEnter: true } && !IsBusy;
    public RelayCommand OpenBatchAiCommand { get; }
    public event EventHandler<BatchAiViewModel>? BatchAiRequested;

    public BatchAiViewModel CreateBatchAiViewModel(string targetFolderPath) =>
        new(targetFolderPath, _folders, _aiRecords ?? throw new InvalidOperationException("無法使用 AI 紀錄。"),
            _client, _secrets, _shell, _settings,
            () => TrackPending(LoadAsync(_baseView, CurrentPath, selectPath: SelectedEntry?.Path)),
            _browser.CurrentRuleBundle.Rules);

    private void OpenBatchAi(object? parameter)
    {
        var path = parameter is "selected" && SelectedEntry is { CanEnter: true } folder
            ? folder.Path : CanOpenBatchAi ? CurrentPath : null;
        if (path == null) return;
        if (_aiRecords == null) { ErrorMessage = "無法使用 AI 紀錄。"; return; }
        BatchAiRequested?.Invoke(this, CreateBatchAiViewModel(path));
    }

    public RecyclePreflightResult? SelectedRecyclePreflight { get; private set; }
    public bool CanRequestRecycle => SelectedEntry != null && !IsBusy && SelectedRecyclePreflight is { CanRecycle: true };
    public string? SelectedRecycleBlockMessage => SelectedEntry != null && SelectedRecyclePreflight is { CanRecycle: false } check
        ? check.BlockMessage : null;
    public AsyncRelayCommand RequestRecycleCommand { get; }
    public event EventHandler<RecycleConfirmViewModel>? RecycleRequested;

    private void EvaluateSelection()
    {
        SelectedRecyclePreflight = SelectedEntry is { } entry ? _recycle?.Evaluate(entry.Snapshot) : null;
        Changed(nameof(SelectedRecyclePreflight));
        Changed(nameof(SelectedRecycleBlockMessage));
    }

    private async Task RequestRecycleAsync()
    {
        if (_recycle == null || SelectedEntry is not { } entry || IsBusy) return;
        if (Inspector.HasPendingChanges && !await Inspector.FlushAsync()) return;
        if (SelectedEntry != entry || IsBusy || Inspector.HasPendingChanges) return;
        EvaluateSelection();
        RefreshCommands();
        if (SelectedRecyclePreflight is not { CanRecycle: true } check)
        {
            ErrorMessage = SelectedRecycleBlockMessage;
            return;
        }
        RecycleRequested?.Invoke(this, new(entry.Snapshot, check, _recycle, _shell,
            () => TrackPending(LoadAsync(_baseView, CurrentPath))));
    }

    public SettingsViewModel CreateSettingsViewModel()
    {
        var repository = _notes as SqliteNoteRepository;
        return new(_settings, _settingsStore, _secrets, _client, _shell, _browser.CurrentRuleBundle,
            repository?.DataDirectory ?? "", repository?.DatabasePath ?? "", ApplyUpdatedSettings);
    }

    public void ApplyUpdatedSettings(AppSettings? settings, RuleBundleLoadResult? reloadedRules)
    {
        if (settings != null)
        {
            var prev = _settings;
            _settings = settings;
            var allowAiLight = settings.AiExplanationLevel == AiExplanationLevel.ReadFilePreview;
            foreach (var entry in _loadedEntries) entry.SetAllowAiLight(allowAiLight);
            Inspector.UpdateSettings(settings);
            if (prev.ShowHiddenFiles != settings.ShowHiddenFiles) Changed(nameof(ShowHiddenFiles));
            if (prev.DefaultSortField != settings.DefaultSortField
                || prev.DefaultSortDescending != settings.DefaultSortDescending
                || prev.SortDownloadsByModifiedDesc != settings.SortDownloadsByModifiedDesc)
            {
                ApplyDefaultSortForPath(CurrentPath);
            }
            BuildPinnedHotspots();
            Changed(nameof(IsCurrentFolderPinned));
            Changed(nameof(CanPinCurrentFolder));
        }
        if (reloadedRules != null)
        {
            _browser.ReloadRules(reloadedRules);
            TrackPending(LoadAsync(_baseView, CurrentPath));
        }
        else if (settings != null)
        {
            ApplyEntriesView();
        }
    }

    public MainViewModel(FolderBrowserService browser, INoteRepository notes, IPlatformShellService shell,
        IReadOnlyDictionary<string, string> folders, ISettingsStore? settingsStore = null,
        ISecretStore? secrets = null, IAiRecordRepository? aiRecords = null, IAiExplanationClient? client = null,
        RuleBundleLoadResult? ruleBundle = null, AppSettings? initialSettings = null,
        SafeRecycleService? recycleService = null)
    {
        (_browser, _notes, _shell) = (browser, notes, shell);
        _settingsStore = settingsStore ?? new JsonSettingsStore();
        _secrets = secrets ?? new WindowsCredentialStore();
        _client = client ?? new HttpAiExplanationClient();
        _folders = folders;
        _aiRecords = aiRecords ?? notes as IAiRecordRepository;
        if (recycleService != null && notes is SqliteNoteRepository repository)
            recycleService = recycleService.WithProtectedDataDirectory(repository.DataDirectory);
        _recycle = recycleService ?? (notes is IOperationLogRepository logs ? new SafeRecycleService(logs, folders) : null);
        _settings = initialSettings ?? _settingsStore.Load();
        if (ruleBundle != null) browser.ReloadRules(ruleBundle);
        OpenSettingsCommand = new(_ => SettingsRequested?.Invoke(this, EventArgs.Empty));
        OpenBatchAiCommand = new(OpenBatchAi, () => CanOpenBatchAi || CanOpenBatchAiForSelectedFolder);
        RequestRecycleCommand = new(_ => RequestRecycleAsync(), Report, () => CanRequestRecycle);
        Inspector = new(notes, OnSaved, shell.OpenSource, Report, aiRecords, new(folders),
            _client, _secrets, shell.CopyText, _settings);
        NavigateInputCommand = new(p => NavigateInputAsync(p as string), Report);
        PickFolderCommand = new(_ => shell.PickFolder() is { } path ? NavigateAsync(path) : Task.CompletedTask, Report);
        ShowAllNotesCommand = new(_ => LoadAsync(AtlasView.AllNotes, CurrentPath, clear: true), Report);
        ShowMissingNotesCommand = new(_ => LoadAsync(AtlasView.MissingNotes, CurrentPath, clear: true), Report);
        EnterCommand = new(p =>
        {
            var entry = p as AtlasEntryViewModel ?? SelectedEntry;
            return entry is { CanEnter: true } ? NavigateAsync(entry.Path) : Task.CompletedTask;
        }, Report, () => SelectedEntry?.CanEnter == true && !IsBusy);
        UpCommand = new(_ => NavigateAsync(ParentOf(CurrentPath!)!), Report,
            () => !IsBusy && CurrentView == AtlasView.Folder && CurrentPath != null && ParentOf(CurrentPath) != null);
        RefreshCommand = new(_ => LoadAsync(_baseView, CurrentPath), Report);
        ClearFiltersCommand = new(_ => LoadAsync(_baseView, CurrentPath, clear: true), Report);
        ClearTagCommand = new(_ => SetTagAsync(null), Report);
        RebindCommand = new(_ => RebindAsync(), Report, () => SelectedEntry is { IsMissing: true, HasNote: true } && !IsBusy);
        OpenInExplorerCommand = new(_ =>
        {
            try
            {
                if (SelectedEntry is { } entry) shell.OpenInExplorer(entry.Path, !entry.IsFolder);
                else if (CurrentPath != null) shell.OpenInExplorer(CurrentPath);
            }
            catch (Exception ex) { Report(ex); }
        }, () => SelectedEntry is { IsMissing: false, IsReparsePoint: false, IsCloudPlaceholder: false }
            || SelectedEntry == null && CurrentView == AtlasView.Folder);
        SetSortFieldCommand = new(p =>
        {
            EntrySortField? target = p switch
            {
                EntrySortField f => f,
                string s when Enum.TryParse<EntrySortField>(s, true, out var parsed) => parsed,
                _ => null
            };
            if (target is not { } field) return;
            if (_sortField == field)
            {
                _sortDescending = !_sortDescending;
                Changed(nameof(SortDescending));
            }
            else
            {
                _sortField = field;
                _sortDescending = field is EntrySortField.Modified or EntrySortField.Size;
                Changed(nameof(SortField));
                Changed(nameof(SortDescending));
            }
            ApplyEntriesView();
        });
        ToggleSortDirectionCommand = new(_ => SortDescending = !SortDescending);
        ToggleHiddenFilesCommand = new(_ => ShowHiddenFiles = !ShowHiddenFiles);
        TogglePinCurrentFolderCommand = new(_ =>
        {
            if (CurrentPath == null) return;
            if (IsCurrentFolderPinned) UnpinFolder(CurrentPath);
            else PinFolder(CurrentPath);
        }, () => CanPinCurrentFolder);
        AddPinnedFolderCommand = new(_ =>
        {
            if (shell.PickFolder() is not { } picked) return Task.CompletedTask;
            PinFolder(picked);
            return NavigateAsync(picked);
        }, Report);
        UnpinFolderCommand = new(p => { if (p is string path) UnpinFolder(path); });

        var hotspots = new List<HotspotItemViewModel>();
        foreach (var (key, title) in new[] { ("Downloads", "下載"), ("Desktop", "桌面"), ("Documents", "文件"),
            ("UserProfile", "使用者目錄"), ("LocalAppData", "軟體資料（Local）"), ("RoamingAppData", "軟體設定（Roaming）") })
        {
            if (folders.TryGetValue(key, out var path))
            {
                hotspots.Add(new(title, path, new AsyncRelayCommand(_ => NavigateAsync(path), Report), key));
                if (NormalizePath(path) is { } norm)
                {
                    _builtInHotspotKeys.Add(PathKey(norm));
                    if (key == "Downloads") _downloadsPath = norm;
                }
            }
        }
        _startPath = hotspots.FirstOrDefault()?.Path;
        hotspots.Add(new("選擇資料夾", null, PickFolderCommand));
        Hotspots = hotspots;
        SoftwareHotspots = hotspots.Where(h => h.Key is "LocalAppData" or "RoamingAppData").ToArray();
        PersonalHotspots = hotspots.Where(h => h.Path != null).Except(SoftwareHotspots).ToArray();
        _sortField = _settings.DefaultSortField;
        _sortDescending = _settings.DefaultSortDescending;
        BuildPinnedHotspots();
    }

    private void Report(Exception error) => ErrorMessage = UserErrorFormatter.Format(error);

    private void RefreshCommands()
    {
        Changed(nameof(CanOpenBatchAi));
        Changed(nameof(CanOpenBatchAiForSelectedFolder));
        Changed(nameof(CanRequestRecycle));
        OpenBatchAiCommand.Refresh();
        RequestRecycleCommand.Refresh();
        EnterCommand.Refresh();
        UpCommand.Refresh();
        OpenInExplorerCommand.Refresh();
        RebindCommand.Refresh();
        TogglePinCurrentFolderCommand.Refresh();
    }

    public async Task InitializeAsync()
    {
        if (_startPath == null) await LoadAsync(AtlasView.AllNotes, null);
        else await NavigateAsync(_startPath);
    }

    public Task NavigateAsync(string path) => LoadAsync(AtlasView.Folder,
        NormalizePath(path) ?? throw new ArgumentException("不支援這個位置。"), clear: true);

    /// <summary>Parses a user-typed or pasted path (supports quotes, %ENV% vars, folders, and files).</summary>
    public void ClearError() => ErrorMessage = null;

    public async Task<bool> NavigateInputAsync(string? rawInput)
    {
        var text = rawInput?.Trim();
        if (string.IsNullOrEmpty(text))
        {
            ErrorMessage = "請輸入或貼上資料夾或檔案路徑。";
            return false;
        }
        // Strip surrounding quotes produced by Windows Explorer's "Copy as path".
        if (text.Length >= 2 && text[0] == '"' && text[^1] == '"') text = text[1..^1].Trim();
        if (text.Contains('%')) text = Environment.ExpandEnvironmentVariables(text).Trim();
        var norm = NormalizePath(text);
        if (norm is null)
        {
            ErrorMessage = "無法辨識這個路徑（目前只支援本機磁碟路徑，例如 C:\\Users）。";
            return false;
        }
        var meta = Win32FileMetadata.Read(norm, out var missing);
        if (missing)
        {
            ErrorMessage = "找不到這個資料夾或檔案，請確認路徑有沒有打錯。";
            return false;
        }
        if (meta is not { } info)
        {
            ErrorMessage = "無法開啟這個位置（可能沒有權限，或路徑經過連結／僅限線上的資料夾）。";
            return false;
        }
        if (info.CanEnter)
        {
            await LoadAsync(AtlasView.Folder, norm, clear: true);
            return ErrorMessage == null && !Inspector.HasPendingChanges && CurrentView == AtlasView.Folder
                && string.Equals(CurrentPath, norm, StringComparison.OrdinalIgnoreCase);
        }
        // Pasted a file, junction, or cloud placeholder: open its parent folder and select it.
        var parent = ParentOf(norm);
        if (parent == null || Win32FileMetadata.Read(parent) is not { CanEnter: true })
        {
            ErrorMessage = info.IsDirectory
                ? "無法直接進入這個資料夾（可能是連結、僅限線上或權限不足）。"
                : "無法開啟這個檔案所在的資料夾。";
            return false;
        }
        await LoadAsync(AtlasView.Folder, parent, clear: true, selectPath: norm);
        return ErrorMessage == null && !Inspector.HasPendingChanges && CurrentView == AtlasView.Folder
            && string.Equals(CurrentPath, parent, StringComparison.OrdinalIgnoreCase);
    }

    private async Task LoadAsync(AtlasView view, string? path, bool clear = false, bool debounce = false, string? selectPath = null)
    {
        _load?.Cancel();
        using var request = new CancellationTokenSource();
        _load = request;
        var token = request.Token;
        if (clear)
        {
            _search = "";
            _tag = null;
            Changed(nameof(SearchText));
            Changed(nameof(SelectedTag));
            Changed(nameof(HasFilters));
            BuildFilters();
        }

        try
        {
            if (debounce) await Task.Delay(180, token);
            IsBusy = true;
            ErrorMessage = null;
            Inspector.Lock(true);
            RefreshCommands();
            if (!await Inspector.FlushAsync()) return;
            token.ThrowIfCancellationRequested();
            var target = HasFilters && view != AtlasView.MissingNotes ? AtlasView.Search : view;
            var items = target == AtlasView.Folder
                ? await _browser.BrowseAsync(path!, token)
                : await _browser.FindNotesAsync(_search, _tag, target == AtlasView.MissingNotes, token);
            token.ThrowIfCancellationRequested();
            var selection = selectPath ?? SelectedEntry?.Path;
            var pathChanged = target == AtlasView.Folder && !string.Equals(CurrentPath, path, StringComparison.OrdinalIgnoreCase);
            _baseView = view;
            CurrentView = target;
            CurrentPath = path;
            Zone = target == AtlasView.Folder ? _browser.ClassifyZone(path!) : BrowseZone.PersonalClutter;
            Breadcrumbs = target == AtlasView.Folder ? BuildBreadcrumbs(path!) : [];
            if (pathChanged) ApplyDefaultSortForPath(path);
            var allowAiLight = _settings.AiExplanationLevel == AiExplanationLevel.ReadFilePreview;
            _loadedEntries = items.Select(x => new AtlasEntryViewModel(x, allowAiLight)).ToArray();
            if (selectPath != null && !ShowHiddenFiles
                && _loadedEntries.Any(x => x.Path.Equals(selectPath, StringComparison.OrdinalIgnoreCase) && x.IsHidden))
            {
                SaveSettingsQuietly(_settings with { ShowHiddenFiles = true });
                Changed(nameof(ShowHiddenFiles));
            }
            ApplyEntriesView(selection, clearSelectionFirst: true);
            Changed(nameof(CurrentView));
            Changed(nameof(CurrentPath));
            Changed(nameof(Zone));
            Changed(nameof(Breadcrumbs));
            Changed(nameof(IsCurrentFolderPinned));
            Changed(nameof(CanPinCurrentFolder));
            await UpdateTagsAsync();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { if (!token.IsCancellationRequested) Report(ex); }
        finally
        {
            if (_load == request)
            {
                _load = null;
                IsBusy = false;
                Inspector.Lock(false);
                RefreshCommands();
            }
        }
    }

    private IReadOnlyList<BreadcrumbItemViewModel> BuildBreadcrumbs(string path)
    {
        var crumbs = new List<BreadcrumbItemViewModel>();
        for (var current = path; current != null; current = ParentOf(current))
        {
            var destination = current;
            crumbs.Add(new(DisplayName(destination), destination,
                new AsyncRelayCommand(_ => NavigateAsync(destination), Report)));
        }
        crumbs.Reverse();
        return crumbs;
    }

    private void OnSaved()
    {
        RebindCommand.Refresh();
        if (CurrentView != AtlasView.Folder && _loadedEntries.Any(e => !e.HasNote))
        {
            _loadedEntries = _loadedEntries.Where(e => e.HasNote).ToArray();
            ApplyEntriesView(SelectedEntry?.Path);
        }
        TrackPending(UpdateTagsAsync());
    }

    private void ApplyDefaultSortForPath(string? path)
    {
        var isDownloads = _settings.SortDownloadsByModifiedDesc && _downloadsPath != null && path != null
            && path.Equals(_downloadsPath, StringComparison.OrdinalIgnoreCase);
        var nextField = isDownloads ? EntrySortField.Modified : _settings.DefaultSortField;
        var nextDesc = isDownloads || _settings.DefaultSortDescending;
        var changedField = _sortField != nextField;
        var changedDesc = _sortDescending != nextDesc;
        _sortField = nextField;
        _sortDescending = nextDesc;
        if (changedField) Changed(nameof(SortField));
        if (changedDesc) Changed(nameof(SortDescending));
    }

    private void ApplyEntriesView(string? preservePath = null, bool clearSelectionFirst = false)
    {
        var targetSelection = preservePath ?? SelectedEntry?.Path;
        IEnumerable<AtlasEntryViewModel> filtered = CurrentView == AtlasView.Folder && !ShowHiddenFiles
            ? _loadedEntries.Where(e => !e.IsHidden)
            : _loadedEntries;

        var sorted = CurrentView == AtlasView.Folder
            ? SortEntries(filtered)
            : filtered.ToArray();

        Entries = sorted;
        if (clearSelectionFirst)
        {
            SelectedEntry = null;
            Changed(nameof(Entries));
            Changed(nameof(HiddenItemCount));
            SelectedEntry = Entries.FirstOrDefault(x => x.Path.Equals(targetSelection, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            Changed(nameof(Entries));
            Changed(nameof(HiddenItemCount));
            if (SelectedEntry != null && !Entries.Contains(SelectedEntry))
                SelectedEntry = Entries.FirstOrDefault(x => x.Path.Equals(targetSelection, StringComparison.OrdinalIgnoreCase));
        }
    }

    private AtlasEntryViewModel[] SortEntries(IEnumerable<AtlasEntryViewModel> source)
    {
        // Always keep folders grouped before files (matching Windows File Explorer).
        var ordered = source.OrderByDescending(e => e.IsFolder);
        ordered = (_sortField, _sortDescending) switch
        {
            (EntrySortField.Name, false) => ordered.ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            (EntrySortField.Name, true) => ordered.ThenByDescending(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            (EntrySortField.Modified, false) => ordered.ThenBy(e => e.LastModifiedUtc ?? DateTimeOffset.MinValue)
                .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            (EntrySortField.Modified, true) => ordered.ThenByDescending(e => e.LastModifiedUtc ?? DateTimeOffset.MinValue)
                .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            (EntrySortField.Size, false) => ordered.ThenBy(e => e.FileSizeBytes ?? -1L)
                .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            (EntrySortField.Size, true) => ordered.ThenByDescending(e => e.FileSizeBytes ?? -1L)
                .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            (EntrySortField.Type, false) => ordered.ThenBy(e => e.FileExtension, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            (EntrySortField.Type, true) => ordered.ThenByDescending(e => e.FileExtension, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase),
            _ => ordered.ThenBy(e => e.DisplayName, StringComparer.CurrentCultureIgnoreCase)
        };
        return ordered.ToArray();
    }

    private void PinFolder(string rawPath)
    {
        var norm = NormalizePath(rawPath);
        if (norm == null || _builtInHotspotKeys.Contains(PathKey(norm))) return;
        if (_settings.PinnedFolders.Any(p => p.Equals(norm, StringComparison.OrdinalIgnoreCase))) return;
        var updated = _settings.PinnedFolders.Append(norm).ToArray();
        SaveSettingsQuietly(_settings with { PinnedFolders = updated });
        BuildPinnedHotspots();
        Changed(nameof(IsCurrentFolderPinned));
        Changed(nameof(CanPinCurrentFolder));
        TogglePinCurrentFolderCommand.Refresh();
    }

    private void UnpinFolder(string rawPath)
    {
        var norm = NormalizePath(rawPath) ?? rawPath;
        var updated = _settings.PinnedFolders.Where(p => !p.Equals(norm, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (updated.Length == _settings.PinnedFolders.Count) return;
        SaveSettingsQuietly(_settings with { PinnedFolders = updated });
        BuildPinnedHotspots();
        Changed(nameof(IsCurrentFolderPinned));
        Changed(nameof(CanPinCurrentFolder));
        TogglePinCurrentFolderCommand.Refresh();
    }

    private void BuildPinnedHotspots()
    {
        PinnedHotspots = _settings.PinnedFolders
            .Select(path => NormalizePath(path))
            .Where(norm => norm != null && !_builtInHotspotKeys.Contains(PathKey(norm)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(norm => new HotspotItemViewModel(
                DisplayName(norm!),
                norm!,
                new AsyncRelayCommand(_ => NavigateAsync(norm!), Report),
                "Pinned",
                new RelayCommand(_ => UnpinFolder(norm!))))
            .ToArray();
        Changed(nameof(PinnedHotspots));
    }

    private void SaveSettingsQuietly(AppSettings next)
    {
        _settings = next;
        try { _settingsStore.Save(next); }
        catch (Exception ex) { Report(ex); }
    }

    private async Task UpdateTagsAsync()
    {
        var version = ++_tagVersion;
        try
        {
            var counts = await _notes.GetAllTagsWithCountsAsync();
            if (_tagVersion != version) return;
            _counts = counts;
            BuildFilters();
        }
        catch (Exception ex) { Report(ex); }
    }

    private void BuildFilters()
    {
        TagFilters = _counts.Select(t => new TagFilterItemViewModel(t.Tag, t.Count,
            string.Equals(t.Tag, _tag, StringComparison.OrdinalIgnoreCase), new AsyncRelayCommand(_ =>
                SetTagAsync(string.Equals(t.Tag, _tag, StringComparison.OrdinalIgnoreCase) ? null : t.Tag), Report))).ToArray();
        Changed(nameof(TagFilters));
    }

    private Task SetTagAsync(string? tag)
    {
        _tag = tag;
        Changed(nameof(SelectedTag));
        Changed(nameof(HasFilters));
        BuildFilters();
        return LoadAsync(_baseView, CurrentPath);
    }

    private async Task RebindAsync()
    {
        var entry = SelectedEntry;
        if (entry is not { IsMissing: true }) return;
        var location = entry.IsFolder ? _shell.PickFolder() : _shell.PickFile();
        if (location is null) return;
        if (Win32FileMetadata.Read(location) is not { IsReparsePoint: false } info || info.IsDirectory != entry.IsFolder)
        {
            ErrorMessage = "無法使用這個位置，請重新選擇。";
            return;
        }
        Inspector.Lock(true);
        try
        {
            if (!await Inspector.FlushAsync() || entry.ItemId is not long id) return;
            var result = await _notes.RebindItemPathAsync(id, location, entry.ItemType);
            if (result == RebindResult.Success) await LoadAsync(_baseView, CurrentPath);
            else ErrorMessage = result == RebindResult.Conflict ? "這個位置已有備註，請選擇其他位置。" : "找不到原本的備註。";
        }
        finally { if (!IsBusy) Inspector.Lock(false); }
    }
}
