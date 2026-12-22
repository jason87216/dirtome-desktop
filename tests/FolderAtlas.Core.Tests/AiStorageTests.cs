using System.IO.Compression;
using FolderAtlas.Core.Probe;
using FolderAtlas.Core.Rules;
using FolderAtlas.Core.Services;
using FolderAtlas.Core.Storage;
using Microsoft.Data.Sqlite;

namespace FolderAtlas.Core.Tests;

public class AiStorageTests : RepositoryTest
{
    [Fact]
    public async Task RealV1UpgradePreservesItemsAndNotes()
    {
        var path = Path.Combine(Root, "legacy.db");
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString()))
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE items (
                    id INTEGER PRIMARY KEY, normalized_path TEXT NOT NULL, path_key TEXT NOT NULL UNIQUE,
                    item_type TEXT NOT NULL CHECK(item_type IN ('File','Folder')), display_name TEXT NOT NULL,
                    ntfs_volume_serial INTEGER, ntfs_file_id INTEGER, created_at TEXT NOT NULL, updated_at TEXT NOT NULL
                );
                CREATE TABLE user_notes (
                    item_id INTEGER PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
                    note_text TEXT NOT NULL, tags_json TEXT NOT NULL, updated_at TEXT NOT NULL
                );
                INSERT INTO items VALUES (42,'D:/Example','d:/example','Folder','Example',12,123,
                    '2025-01-01T00:00:00Z','2025-01-02T00:00:00Z');
                INSERT INTO user_notes VALUES (42,'保留這份備註','["工作","舊資料"]','2025-01-02T00:00:00Z');
                PRAGMA user_version=1;
                """;
            cmd.ExecuteNonQuery();
            var upgraded = new SqliteNoteRepository(path);
            cmd.CommandText = "PRAGMA user_version";
            Assert.Equal(2L, cmd.ExecuteScalar());
            var note = Assert.Single(await upgraded.GetAllNotedItemsAsync());
            Assert.Equal(42, note.ItemId);
            Assert.Equal(12u, note.NtfsVolumeSerial);
            Assert.Equal(123ul, note.NtfsFileId);
            Assert.Equal("保留這份備註", note.NoteText);
            Assert.Equal(new[] { "工作", "舊資料" }, note.Tags);
            Assert.Equal(DateTimeOffset.Parse("2025-01-02T00:00:00Z"), note.UpdatedAt);
            var record = await upgraded.SaveAiRecordAsync(note.NormalizedPath, note.ItemType,
                AiSourceMode.ManualPaste, "", "", "", "用途");
            Assert.Equal(note.ItemId, record.ItemId);
        }
    }

    [Fact]
    public async Task IndependentUpdatesRebindAndPruning()
    {
        const string path = "D:/report", next = "D:/moved";
        var note = await Notes.UpsertNoteAsync(path, AtlasItemType.File, "私人", ["工作"]);
        await Notes.SaveAiRecordAsync(path, AtlasItemType.File, AiSourceMode.ManualPaste, "", "", "", "初稿");
        var answer = await Notes.SaveAiRecordAsync(path, AtlasItemType.File, AiSourceMode.Ollama, "本機", "model", "問", "答");
        Assert.Empty(await Notes.SearchNotesAsync("答", null));
        Assert.Equal(note!.UpdatedAt, (await Notes.GetNoteByPathAsync(path))!.UpdatedAt);
        Assert.Equal(RebindResult.Success, await Notes.RebindItemPathAsync(note.ItemId, next, AtlasItemType.File));
        Assert.Null(await Notes.GetAiRecordByPathAsync(path));
        Assert.Equal(answer with { PathKey = "d:/moved" }, await Notes.GetAiRecordByPathAsync(next));
        await Notes.DeleteAiRecordAsync(next);
        Assert.Null(await Notes.GetAiRecordByPathAsync(next));
        var rebound = await Notes.GetNoteByPathAsync(next);
        Assert.Equal(note.NoteText, rebound?.NoteText);
        Assert.Equal(note.Tags, rebound!.Tags);
        Assert.Equal(note.UpdatedAt, rebound.UpdatedAt);
        var saved = await Notes.SaveAiRecordAsync(next, AtlasItemType.File, AiSourceMode.OpenAiCompatible, "服務", "m", "p", "r");
        await Notes.UpsertNoteAsync(next, AtlasItemType.File, "", []);
        Assert.Empty(await Notes.GetAllNotedItemsAsync());
        Assert.Equal(saved, Assert.Single(await Notes.GetAiRecordsByPathsAsync(["D:/MOVED", path])).Value);
        await Notes.DeleteAiRecordAsync(next);
        Assert.Equal(RebindResult.NotFound, await Notes.RebindItemPathAsync(note.ItemId, path, AtlasItemType.File));
    }

    [Fact]
    public void MissingCustomSourceFallsBackToDefaultWithWarning()
    {
        var normal = RuleBundleLoader.LoadDefaultWithInfo();
        var fallback = RuleBundleLoader.LoadDefaultWithInfo(Path.Combine(Root, "missing.json.gz"));
        Assert.NotEmpty(fallback.ErrorMessage!);
        Assert.Equal(normal.IsLoaded, fallback.IsLoaded);
        Assert.Equal(normal.Revision, fallback.Revision);
        Assert.Equal(RuleBundleLoader.LoadDefault().Select(rule => rule.Id), fallback.Rules.Select(rule => rule.Id));
#if DEBUG
        Assert.True(normal.IsLoaded, normal.ErrorMessage);
        Assert.NotNull(normal.Revision);
        Assert.NotEmpty(normal.Rules);
#endif
    }

    [Fact]
    public async Task ReloadChangesRulesAndKeepsAiSeparateInBothViews()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Root, "browse")).FullName;
        var child = Directory.CreateDirectory(Path.Combine(dir, "Demo")).FullName;
        var roots = new Dictionary<string, string>();
        var browser = new FolderBrowserService(Notes, roots, [], new LocalProbeService([], roots), Notes);
        var path = Path.Combine(Root, "custom.json.gz");
        File.WriteAllText(path, "bad");
        var failure = RuleBundleLoader.LoadDefaultWithInfo(path);
        Assert.False(failure.IsLoaded);
        Assert.NotEmpty(failure.ErrorMessage!);
        using (var writer = new StreamWriter(new GZipStream(File.Create(path), CompressionMode.Compress)))
            writer.Write("""
                {"schema":1,"revision":24,"rules":[{"id":"test.rule","match":{"paths":["**/Demo"]},
                "facts":{"required_by":"program","user_data":"unknown","recovery":"unknown"},"text":{"name":"示例"}}]}
                """);
        var result = RuleBundleLoader.LoadDefaultWithInfo(path);
        Assert.True(result.IsLoaded);
        Assert.Equal(path, result.SourcePath);
        Assert.Equal(24, result.Revision);
        await Notes.UpsertNoteAsync(child, AtlasItemType.Folder, "個人", []);
        var ai = await Notes.SaveAiRecordAsync(child, AtlasItemType.Folder, AiSourceMode.ManualPaste, "", "", "", "安全綠燈");
        Assert.Equal(SafetyLight.White, Assert.Single(await browser.BrowseAsync(dir)).Evaluation.Light);
        browser.ReloadRules(result);
        Assert.Same(result, browser.CurrentRuleBundle);
        foreach (var view in new[] { await browser.BrowseAsync(dir), await browser.FindNotesAsync("個人", null) })
        {
            var row = Assert.Single(view);
            Assert.Equal(ai, row.AiRecord);
            Assert.Equal(SafetyLight.Red, row.Evaluation.Light);
            Assert.Equal("示例", row.Evaluation.PrimaryRule?.Text.Name);
        }
    }
}
