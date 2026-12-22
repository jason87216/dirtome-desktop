using FolderAtlas.Core.Ai;
using FolderAtlas.Core.Rules;
using FolderAtlas.Core.Settings;
using FolderAtlas.App.Services;
using FolderAtlas.Core.Services;
using FolderAtlas.Core.Storage;
using FolderAtlas.Core.Win32;
using static FolderAtlas.Core.Win32.WindowsPathHelper;

namespace FolderAtlas.App.ViewModels;

public enum AtlasView { Folder, AllNotes, MissingNotes, Search }

public sealed class MainViewModel : ObservableObject
{
    private readonly FolderBrowserService _browser;
    private readonly INoteRepository _notes;
    private readonly IPlatformShellService _shell;
    private readonly string? _startPath;
    private readonly ISettingsStore _settingsStore;
    private readonly ISecretStore _secrets;
    private readonly IAiExplanationClient _client;
    private AppSettings _settings;
    private AtlasEntryViewModel? _selected;
    private string _search = "";
    private string? _tag;
    private string? _error;
    private bool _busy;
    private AtlasView _baseView = AtlasView.AllNotes;
    private CancellationTokenSource? _load;
    private int _tagVersion;
    internal Task PendingRefresh { get; private set; } = Task.CompletedTask;
    private IReadOnlyList<TagCount> _counts = [];

    public IReadOnlyList<HotspotItemViewModel> Hotspots { get; }
    public IReadOnlyList<HotspotItemViewModel> PersonalHotspots { get; }
    public IReadOnlyList<HotspotItemViewModel> SoftwareHotspots { get; }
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
            RefreshCommands();
        }
    }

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

    public RelayCommand OpenSettingsCommand { get; }
    public event EventHandler? SettingsRequested;

    public SettingsViewModel CreateSettingsViewModel()
    {
        var repository = _notes as SqliteNoteRepository;
        return new(_settings, _settingsStore, _secrets, _client, _shell, _browser.CurrentRuleBundle,
            repository?.DataDirectory ?? "", repository?.DatabasePath ?? "", ApplyUpdatedSettings);
    }

    public void ApplyUpdatedSettings(AppSettings settings, RuleBundleLoadResult? reloadedRules)
    {
        _settings = settings;
        Inspector.UpdateSettings(settings);
        if (reloadedRules == null) return;
        _browser.ReloadRules(reloadedRules);
        PendingRefresh = LoadAsync(_baseView, CurrentPath);
    }

    public MainViewModel(FolderBrowserService browser, INoteRepository notes, IPlatformShellService shell,
        IReadOnlyDictionary<string, string> folders, ISettingsStore? settingsStore = null,
        ISecretStore? secrets = null, IAiRecordRepository? aiRecords = null, IAiExplanationClient? client = null,
        RuleBundleLoadResult? ruleBundle = null, AppSettings? initialSettings = null)
    {
        (_browser, _notes, _shell) = (browser, notes, shell);
        _settingsStore = settingsStore ?? new JsonSettingsStore();
        _secrets = secrets ?? new WindowsCredentialStore();
        _client = client ?? new HttpAiExplanationClient();
        _settings = initialSettings ?? _settingsStore.Load();
        if (ruleBundle != null) browser.ReloadRules(ruleBundle);
        OpenSettingsCommand = new(_ => SettingsRequested?.Invoke(this, EventArgs.Empty));
        Inspector = new(notes, OnSaved, shell.OpenSource, Report, aiRecords, new(folders),
            _client, _secrets, shell.CopyText, _settings);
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

        var hotspots = new List<HotspotItemViewModel>();
        foreach (var (key, title) in new[] { ("Downloads", "下載"), ("Desktop", "桌面"), ("Documents", "文件"),
            ("UserProfile", "使用者目錄"), ("LocalAppData", "軟體資料（Local）"), ("RoamingAppData", "軟體設定（Roaming）") })
        {
            if (folders.TryGetValue(key, out var path))
                hotspots.Add(new(title, path, new AsyncRelayCommand(_ => NavigateAsync(path), Report), key));
        }
        _startPath = hotspots.FirstOrDefault()?.Path;
        hotspots.Add(new("選擇資料夾", null, PickFolderCommand));
        Hotspots = hotspots;
        SoftwareHotspots = hotspots.Where(h => h.Key is "LocalAppData" or "RoamingAppData").ToArray();
        PersonalHotspots = hotspots.Where(h => h.Path != null).Except(SoftwareHotspots).ToArray();
    }

    private void Report(Exception error) => ErrorMessage = error.Message;

    private void RefreshCommands()
    {
        EnterCommand.Refresh();
        UpCommand.Refresh();
        OpenInExplorerCommand.Refresh();
        RebindCommand.Refresh();
    }

    public async Task InitializeAsync()
    {
        if (_startPath == null) await LoadAsync(AtlasView.AllNotes, null);
        else await NavigateAsync(_startPath);
    }

    public Task NavigateAsync(string path) => LoadAsync(AtlasView.Folder,
        NormalizePath(path) ?? throw new ArgumentException("不支援這個位置。"), clear: true);

    private async Task LoadAsync(AtlasView view, string? path, bool clear = false, bool debounce = false)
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
            var selection = SelectedEntry?.Path;
            _baseView = view;
            CurrentView = target;
            CurrentPath = path;
            Zone = target == AtlasView.Folder ? _browser.ClassifyZone(path!) : BrowseZone.PersonalClutter;
            Breadcrumbs = target == AtlasView.Folder ? BuildBreadcrumbs(path!) : [];
            Entries = items.Select(x => new AtlasEntryViewModel(x)).ToArray();
            SelectedEntry = null;
            Changed(nameof(Entries));
            SelectedEntry = Entries.FirstOrDefault(x => x.Path.Equals(selection, StringComparison.OrdinalIgnoreCase));
            Changed(nameof(CurrentView));
            Changed(nameof(CurrentPath));
            Changed(nameof(Zone));
            Changed(nameof(Breadcrumbs));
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
        if (CurrentView != AtlasView.Folder && Entries.Any(e => !e.HasNote))
        {
            Entries = Entries.Where(e => e.HasNote).ToArray();
            if (SelectedEntry is { HasNote: false }) SelectedEntry = null;
            Changed(nameof(Entries));
        }
        PendingRefresh = UpdateTagsAsync();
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
