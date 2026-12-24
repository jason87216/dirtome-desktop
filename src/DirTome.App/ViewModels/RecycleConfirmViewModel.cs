using DirTome.App.Services;
using DirTome.Core.Rules;
using DirTome.Core.Services;
using DirTome.Core.Storage;
using DirTome.Core.Win32;

namespace DirTome.App.ViewModels;

public sealed class RecycleConfirmViewModel : ObservableObject
{
    private readonly RecyclePreflightResult _preflight;
    private bool _busy;
    private string? _error;
    private RecycleExecutionResult? _result;

    public RecycleConfirmViewModel(AtlasItemSnapshot snapshot, RecyclePreflightResult preflight,
        SafeRecycleService recycleService, IPlatformShellService shell, Action onRecycled)
    {
        _preflight = preflight;
        NormalizedPath = preflight.NormalizedPath ?? snapshot.NormalizedPath;
        OpenUninstallCommand = new(_ =>
        {
            ErrorMessage = null;
            try { shell.OpenUninstallSettings(); }
            catch (Exception) { ErrorMessage = "無法開啟 Windows 設定，請從「設定」的「應用程式」解除安裝。"; }
        }, () => !IsBusy && !Succeeded);
        ConfirmRecycleCommand = new(async _ =>
        {
            IsBusy = true;
            ErrorMessage = null;
            Result = null;
            try
            {
                Result = await recycleService.MoveToRecycleBinAsync(snapshot, preflight);
                if (Succeeded) onRecycled();
                else ErrorMessage = string.IsNullOrWhiteSpace(Result.Message)
                    ? "無法移至資源回收筒，已停止操作。" : Result.Message;
            }
            finally { IsBusy = false; }
        }, _ => ErrorMessage = Succeeded ? "已移至資源回收筒，請手動重新整理清單。" : "無法移至資源回收筒，請確認項目位置與權限。",
            () => !IsBusy && !Succeeded && preflight.CanRecycle &&
                Result?.Status != RecycleExecutionStatus.RecycleOutcomeUncertain &&
                Result?.ErrorCode is not ("RECYCLE_ITEM_NOT_CONFIRMED" or "IDENTITY_MISMATCH"));
    }

    public string DisplayName => _preflight.DisplayName;
    public string NormalizedPath { get; }
    public bool IsFolder => _preflight.ItemType == AtlasItemType.Folder;
    public SafetyLight SafetyLight => _preflight.SafetyLight;
    public string? RuleName => _preflight.RuleName;
    public string? IfDeleted => _preflight.IfDeleted;
    public bool IsRedWarning => _preflight.IsRedWarning;
    public bool IsProgramBody => _preflight.IsProgramBody;
    public bool IsCloudSynced => _preflight.IsCloudSynced;
    public bool HasUserNote => _preflight.HasUserNote;
    public string UserNoteText => _preflight.UserNoteText;
    public IReadOnlyList<string> UserTags => _preflight.UserTags;
    public bool IsBusy
    {
        get => _busy;
        private set
        {
            if (Set(ref _busy, value)) OpenUninstallCommand.Refresh();
        }
    }
    public bool Succeeded => Result?.Status == RecycleExecutionStatus.Succeeded;
    public string? ErrorMessage { get => _error; private set => Set(ref _error, value); }
    public RecycleExecutionResult? Result
    {
        get => _result;
        private set { if (Set(ref _result, value)) Changed(nameof(Succeeded)); }
    }
    public RelayCommand OpenUninstallCommand { get; }
    public AsyncRelayCommand ConfirmRecycleCommand { get; }
}
