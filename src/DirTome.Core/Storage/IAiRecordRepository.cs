using System.Collections;
using DirTome.Core.Rules;

namespace DirTome.Core.Storage;

public enum AiSourceMode { ManualPaste, OpenAiCompatible, Ollama, LocalAgent }

public sealed record AiRecord(long ItemId, string PathKey, AiSourceMode SourceMode, string ProviderLabel,
    string ModelName, string PromptText, string ResponseText, DateTimeOffset UpdatedAt,
    SafetyLight? SuggestedLight = null, bool PreferAiPurpose = false, bool PreferAiLight = false);

public sealed record AiRecordBatchEntry(string RawPath, AtlasItemType ItemType, string ResponseText,
    bool AllowOverwrite = true, string? PromptText = null, SafetyLight? SuggestedLight = null);

public sealed class AiRecordBatchResult(IReadOnlyList<AiRecord> records, int overwrittenCount) : IReadOnlyList<AiRecord>
{
    public int OverwrittenCount { get; } = overwrittenCount;
    public int Count => records.Count;
    public AiRecord this[int index] => records[index];
    public IEnumerator<AiRecord> GetEnumerator() => records.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => records.GetEnumerator();
}

public interface IAiRecordRepository
{
    Task<AiRecord?> GetAiRecordByPathAsync(string rawPath);
    Task<IReadOnlyDictionary<string, AiRecord>> GetAiRecordsByPathsAsync(IEnumerable<string> paths);
    Task<IReadOnlySet<string>> GetAiRecordPathKeysUnderFolderAsync(string rootPath);
    Task<AiRecord> SaveAiRecordAsync(string rawPath, AtlasItemType itemType, AiSourceMode sourceMode,
        string providerLabel, string modelName, string promptText, string responseText,
        SafetyLight? suggestedLight = null);
    Task<IReadOnlyList<AiRecord>> SaveAiRecordsBatchAsync(IEnumerable<AiRecordBatchEntry> entries,
        AiSourceMode sourceMode, string providerLabel, string modelName, string promptText);
    Task<AiRecordBatchResult> SaveAiRecordsBatchAsync(IEnumerable<AiRecordBatchEntry> entries,
        AiSourceMode sourceMode, string providerLabel, string modelName, string promptText,
        bool overwriteExisting = true);
    Task<AiRecord?> UpdateAiDisplayPreferencesAsync(string rawPath, bool preferAiPurpose, bool preferAiLight) =>
        Task.FromResult<AiRecord?>(null);
    Task DeleteAiRecordAsync(string rawPath);
}
