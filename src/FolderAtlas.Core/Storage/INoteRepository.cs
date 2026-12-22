namespace FolderAtlas.Core.Storage;

public enum AtlasItemType { File, Folder }
public enum RebindResult { Success, Conflict, NotFound }

public sealed record NotedItem(long ItemId, string NormalizedPath, string PathKey, AtlasItemType ItemType,
    string DisplayName, string NoteText, IReadOnlyList<string> Tags, DateTimeOffset UpdatedAt,
    uint? NtfsVolumeSerial, ulong? NtfsFileId);

public sealed record TagCount(string Tag, int Count);

public interface INoteRepository
{
    Task<NotedItem?> UpsertNoteAsync(string rawPath, AtlasItemType itemType, string noteText, IEnumerable<string> tags);
    Task<NotedItem?> GetNoteByPathAsync(string rawPath);
    Task<IReadOnlyDictionary<string, NotedItem>> GetNotesByPathsAsync(IEnumerable<string> paths);
    Task<IReadOnlyList<NotedItem>> SearchNotesAsync(string? query, string? tagFilter);
    Task<IReadOnlyList<TagCount>> GetAllTagsWithCountsAsync();
    Task<IReadOnlyList<NotedItem>> GetAllNotedItemsAsync();
    Task<IReadOnlyList<NotedItem>> GetMissingNotedItemsAsync(Func<string, bool> pathExists);
    Task<RebindResult> RebindItemPathAsync(long itemId, string newRawPath, AtlasItemType newItemType);
}
