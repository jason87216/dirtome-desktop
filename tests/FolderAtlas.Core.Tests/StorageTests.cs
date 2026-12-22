using FolderAtlas.Core.Storage;
using Microsoft.Data.Sqlite;

namespace FolderAtlas.Core.Tests;

public abstract class RepositoryTest : IDisposable
{
    protected string Root { get; } = Path.Combine(AppContext.BaseDirectory, "sandbox-" + Guid.NewGuid().ToString("N"));
    protected string Database => Path.Combine(Root, "notes.db");
    protected SqliteNoteRepository Notes { get; }

    protected RepositoryTest() => Notes = new(Database);
    public void Dispose() => Directory.Delete(Root, recursive: true);
}

public class StorageTests : RepositoryTest
{
    private object? Scalar(string sql)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Database, Pooling = false }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = sql;
        return cmd.ExecuteScalar();
    }

    [Fact]
    public async Task SchemaMigrationIsIdempotentAndRejectsFutureVersions()
    {
        Assert.Equal(2L, Scalar("PRAGMA user_version"));
        Assert.Equal("wal", Scalar("PRAGMA journal_mode"));
        Assert.Equal(3L, Scalar("SELECT count(*) FROM sqlite_master WHERE type='table'"));
        await Notes.UpsertNoteAsync("D:/stored", AtlasItemType.File, "留著", []);
        var reopened = new SqliteNoteRepository(Database);
        Assert.Equal("留著", (await reopened.GetNoteByPathAsync("D:/stored"))?.NoteText);
        Scalar("PRAGMA user_version = 3");
        Assert.Throws<InvalidDataException>(() => new SqliteNoteRepository(Database));
        Assert.Equal(3L, Scalar("PRAGMA user_version"));
    }

    [Fact]
    public async Task UpsertPreservesIdentityAndClearingCascades()
    {
        var first = await Notes.UpsertNoteAsync(@"d:\Project\檔案.txt", AtlasItemType.File, "備註", ["查看"]);
        var edited = await Notes.UpsertNoteAsync("D:/PROJECT/檔案.txt", AtlasItemType.File, "更新", ["work", "WORK", " "]);
        Assert.NotNull(first);
        Assert.Equal(first.ItemId, edited?.ItemId);
        var item = Assert.Single(await Notes.GetAllNotedItemsAsync());
        Assert.Equal("更新", item.NoteText);
        Assert.Equal("work", Assert.Single(item.Tags));
        await Notes.UpsertNoteAsync(first.NormalizedPath, AtlasItemType.File, "", ["單一標籤"]);
        Assert.Single(await Notes.GetAllNotedItemsAsync());
        Assert.Null(await Notes.UpsertNoteAsync(first.NormalizedPath, AtlasItemType.File, " ", []));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM items"));
        Assert.Equal(0L, Scalar("SELECT count(*) FROM user_notes"));
    }

    [Fact]
    public async Task LiteralSearchAndExactTagsAcrossFolders()
    {
        await Notes.UpsertNoteAsync("D:/文稿/Draft.txt", AtlasItemType.File, "年度報告 50%_done", [" 工作 ", "Project", "待整理"]);
        await Notes.UpsertNoteAsync("D:/Others/B", AtlasItemType.Folder, "report", ["工作", "projectX"]);
        foreach (var query in new[] { "報告", "文稿", "draFT", "待整", "%", "_", "50%_d" })
            Assert.Equal("Draft.txt", Assert.Single(await Notes.SearchNotesAsync(query, null)).DisplayName);
        Assert.Empty(await Notes.SearchNotesAsync("' OR 1=1 --", null));
        Assert.Empty(await Notes.SearchNotesAsync("report", "PROJECT"));
        Assert.Single(await Notes.SearchNotesAsync(null, "PROJECT"));
        Assert.Equal(2, (await Notes.SearchNotesAsync(null, "工作")).Count);
        var counts = await Notes.GetAllTagsWithCountsAsync();
        Assert.Equal(new TagCount("工作", 2), counts[0]);
        Assert.Equal(4, counts.Count);
        var batch = await Notes.GetNotesByPathsAsync(Enumerable.Range(0, 1200).Select(x => $"C:/{x}").Append(@"D:\OTHERS\b"));
        Assert.Equal("report", Assert.Single(batch).Value.NoteText);
        Assert.Empty(await Notes.GetNotesByPathsAsync([]));
    }

    [Fact]
    public async Task MissingAndRebindingAreNonDestructive()
    {
        var a = await Notes.UpsertNoteAsync("D:/A", AtlasItemType.File, "a", ["tag"]);
        await Notes.UpsertNoteAsync("D:/B", AtlasItemType.Folder, "b", []);
        var missing = Assert.Single(await Notes.GetMissingNotedItemsAsync(path => path == "D:/B"));
        Assert.Equal(a!.ItemId, missing.ItemId);
        Assert.Equal(RebindResult.Conflict, await Notes.RebindItemPathAsync(missing.ItemId, @"d:\b", AtlasItemType.Folder));
        Assert.Equal("b", (await Notes.GetNoteByPathAsync("D:/B"))?.NoteText);
        Assert.Equal("a", (await Notes.GetNoteByPathAsync("D:/A"))?.NoteText);
        Assert.Equal(RebindResult.NotFound, await Notes.RebindItemPathAsync(-1, "D:/C", AtlasItemType.Folder));
        Assert.Equal(RebindResult.Success, await Notes.RebindItemPathAsync(a.ItemId, "D:/C", AtlasItemType.Folder));
        Assert.Null(await Notes.GetNoteByPathAsync("D:/A"));
        var rebound = await Notes.GetNoteByPathAsync("d:/c");
        Assert.Equal(a.ItemId, rebound?.ItemId);
        Assert.Equal("C", rebound!.DisplayName);
        Assert.Equal(AtlasItemType.Folder, rebound.ItemType);
        Assert.Equal("tag", Assert.Single(rebound.Tags));
        Assert.Equal("a", rebound.NoteText);
    }
}
