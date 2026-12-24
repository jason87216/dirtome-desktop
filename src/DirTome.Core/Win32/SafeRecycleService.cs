using DirTome.Core.Services;
using DirTome.Core.Storage;

namespace DirTome.Core.Win32;

public enum RecycleExecutionStatus { Succeeded, Blocked, CannotRecycleAborted, UserCancelled, Failed, RecycleOutcomeUncertain }

public sealed record RecycleExecutionResult(RecycleExecutionStatus Status, long? LogId, string? ErrorCode, string Message);

public interface IRecycleBinExecutor
{
    DriveRecycleSupport CheckDriveSupport(string normalizedPath);
    RecycleExecutionResult MoveToRecycleBin(string normalizedPath, AtlasItemType itemType, FolderIdentity? expectedIdentity = null);
}

public sealed class SafeRecycleService
{
    private readonly IOperationLogRepository _logs;
    private readonly IRecycleBinExecutor _executor;
    private readonly SafeRecycleGuard _guard;
    private readonly IReadOnlyDictionary<string, string> _knownFolders;

    public SafeRecycleService(IOperationLogRepository logs, IReadOnlyDictionary<string, string> knownFolders,
        IRecycleBinExecutor? executor = null) : this(logs, knownFolders, executor, []) { }

    private readonly IReadOnlyList<string> _additionalRoots;

    private SafeRecycleService(IOperationLogRepository logs, IReadOnlyDictionary<string, string> knownFolders,
        IRecycleBinExecutor? executor, IReadOnlyList<string> additionalRoots)
    {
        _additionalRoots = additionalRoots;
        _knownFolders = knownFolders;
        _logs = logs;
        _executor = executor ?? new Win32RecycleBinExecutor();
        _guard = new(knownFolders, _executor.CheckDriveSupport, additionalProtectedRoots:
            logs is SqliteNoteRepository repository ? [.. additionalRoots, repository.DataDirectory] : additionalRoots);
    }

    public SafeRecycleService WithProtectedDataDirectory(string directory) =>
        new(_logs, _knownFolders, _executor, [.. _additionalRoots, directory]);

    public RecyclePreflightResult Evaluate(AtlasItemSnapshot snapshot) => _guard.Evaluate(snapshot);

    public Task<RecycleExecutionResult> MoveToRecycleBinAsync(AtlasItemSnapshot snapshot,
        CancellationToken cancellationToken) => MoveToRecycleBinAsync(snapshot, null, cancellationToken);

    public async Task<RecycleExecutionResult> MoveToRecycleBinAsync(AtlasItemSnapshot snapshot,
        RecyclePreflightResult? confirmedPreflight = null, CancellationToken cancellationToken = default)
    {
        var check = Evaluate(snapshot);
        if (!check.CanRecycle || check.NormalizedPath is not { } path)
            return new(RecycleExecutionStatus.Blocked, null, check.BlockReason.ToString(), check.BlockMessage!);
        if (cancellationToken.IsCancellationRequested) return Cancelled();

        long id;
        try
        {
            id = await _logs.LogOperationStartedAsync("recycle", path, check.ItemType,
                check.SafetyLight, check.HasUserNote).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return new(RecycleExecutionStatus.Failed, null, "LogStartFailed", "無法儲存操作紀錄，已停止操作。");
        }

        RecycleExecutionResult result;
        try
        {
            // Once Shell starts, wait for its actual outcome even if the caller cancels.
            var confirmed = confirmedPreflight ?? check;
            if (!confirmed.CanRecycle || confirmed.ItemType != check.ItemType ||
                !string.Equals(confirmed.NormalizedPath, path, StringComparison.OrdinalIgnoreCase) ||
                confirmed.TargetIdentity != check.TargetIdentity ||
                confirmed.TargetIdentity == null && _executor is Win32RecycleBinExecutor)
                result = new(RecycleExecutionStatus.Blocked, null, "IDENTITY_MISMATCH",
                    SafeRecycleGuard.BlockMessage(RecycleBlockReason.IdentityMismatch)!);
            else
                result = await Task.Run(() => _executor.MoveToRecycleBin(path, check.ItemType, confirmed.TargetIdentity),
                    cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { result = Cancelled(); }
        catch (Exception)
        {
            result = new(RecycleExecutionStatus.Failed, null, "ExecutionFailed", "移至資源回收筒時發生錯誤，請確認項目位置。");
        }

        var status = result.Status switch
        {
            RecycleExecutionStatus.Succeeded => OperationLogStatus.Succeeded,
            RecycleExecutionStatus.Blocked or RecycleExecutionStatus.CannotRecycleAborted or
                RecycleExecutionStatus.UserCancelled => OperationLogStatus.Aborted,
            _ => OperationLogStatus.Failed
        };
        try
        {
            await _logs.CompleteOperationLogAsync(id, status, result.ErrorCode, result.Message).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // A second attempt could affect a different item at the same path.
            result = result with { ErrorCode = "LogCompletionFailed", Message = result.Message + " 未能更新操作紀錄。" };
        }
        return result with { LogId = id };
    }

    private static RecycleExecutionResult Cancelled() =>
        new(RecycleExecutionStatus.UserCancelled, null, "Cancelled", "已取消操作。");
}
