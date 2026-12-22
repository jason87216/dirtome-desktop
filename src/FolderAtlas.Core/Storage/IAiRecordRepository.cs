namespace FolderAtlas.Core.Storage;

public enum AiSourceMode { ManualPaste, OpenAiCompatible, Ollama }

public sealed record AiRecord(long ItemId, string PathKey, AiSourceMode SourceMode, string ProviderLabel,
    string ModelName, string PromptText, string ResponseText, DateTimeOffset UpdatedAt);

public interface IAiRecordRepository
{
    Task<AiRecord?> GetAiRecordByPathAsync(string rawPath);
    Task<IReadOnlyDictionary<string, AiRecord>> GetAiRecordsByPathsAsync(IEnumerable<string> paths);
    Task<AiRecord> SaveAiRecordAsync(string rawPath, AtlasItemType itemType, AiSourceMode sourceMode,
        string providerLabel, string modelName, string promptText, string responseText);
    Task DeleteAiRecordAsync(string rawPath);
}
