using DirTome.Core.Rules;

namespace DirTome.Core.Storage;

public enum OperationLogStatus { Started, Succeeded, Aborted, Failed }

public sealed record OperationLogEntry(long Id, string OperationType, string TargetPath, AtlasItemType ItemType,
    SafetyLight SafetyLight, bool HadUserNote, OperationLogStatus Status, string? ErrorCode, string? Message,
    DateTimeOffset CreatedAt, DateTimeOffset? CompletedAt);

public interface IOperationLogRepository
{
    Task<long> LogOperationStartedAsync(string operationType, string rawPath, AtlasItemType itemType,
        SafetyLight safetyLight, bool hadUserNote);
    Task CompleteOperationLogAsync(long logId, OperationLogStatus status, string? errorCode = null, string? message = null);
    Task<IReadOnlyList<OperationLogEntry>> GetRecentOperationLogsAsync(int limit = 50);
}
