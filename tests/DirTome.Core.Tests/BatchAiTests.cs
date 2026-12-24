using System.Diagnostics;
using System.Text.Json;
using DirTome.Core.Ai;
using DirTome.Core.Storage;
using static DirTome.Core.Win32.WindowsPathHelper;

namespace DirTome.Core.Tests;

public class BatchAiTests : RepositoryTest
{
    private string Tree => Directory.CreateDirectory(Path.Combine(Root, "tree")).FullName;
    private const AiSourceMode Mode = AiSourceMode.ManualPaste;
    private readonly BatchAiImportService _import = new();

    private string MakeFile(string relative)
    {
        var path = Path.Combine(Tree, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "private file contents");
        return NormalizePath(path)!;
    }

    [Fact]
    public async Task BreadthFirstUsesStableIdsAndClampsDepthAndCount()
    {
        MakeFile("a/b/c.txt");
        MakeFile("z.txt");
        var exporter = new FolderTreeExporter();
        var all = await exporter.ExportAsync(Tree);
        Assert.Equal([1, 2, 3, 4], all.Items.Select(i => i.Id));
        Assert.Equal([1, 1, 2, 3], all.Items.Select(i => i.Depth));
        Assert.Equal("a/b/c.txt", all.Items.Last().RelativePath);
        Assert.False(all.WasTruncated);
        var capped = await exporter.ExportAsync(Tree, new(MaxEntries: 2));
        Assert.True(capped.WasTruncated);
        Assert.Equal(all.Items.Take(2), capped.Items);
        var shallow = await exporter.ExportAsync(Tree, new(MaxDepth: 0));
        Assert.True(shallow.WasTruncated);
        Assert.Equal(capped.Items, shallow.Items);
        Assert.Single((await exporter.ExportAsync(Tree, new(MaxEntries: 0))).Items);
        MakeFile("a/b/c/d/e/f/g/h/i.txt");
        var deep = await exporter.ExportAsync(Tree, new(MaxDepth: 99));
        Assert.True(deep.WasTruncated);
        Assert.Equal(8, deep.Items.Max(i => i.Depth));
        await Assert.ThrowsAsync<IOException>(() => exporter.ExportAsync(Path.Combine(Tree, "z.txt")));
    }

    [Fact]
    public async Task FiltersNoiseHiddenAndExplainedItemsButKeepsUnexplainedChildren()
    {
        foreach (var name in new[] { ".git", "node_modules", ".vs", "BIN", "obj", "__pycache__", ".venv", "dist" })
            MakeFile(name + "/noise");
        File.SetAttributes(MakeFile("hidden"), FileAttributes.Hidden);
        MakeFile("known/child");
        var explained = new HashSet<string> { PathKey(NormalizePath(Tree + "/known")!) };
        var exporter = new FolderTreeExporter();
        var result = await exporter.ExportAsync(Tree, new(SkipAlreadyExplained: true), explained);
        Assert.Equal("known/child", Assert.Single(result.Items).RelativePath);
        Assert.Equal((8, 1, 1), (result.SkippedNoiseCount, result.SkippedHiddenCount, result.SkippedExplainedCount));
        var all = await exporter.ExportAsync(Tree, new(IncludeHidden: true, ExcludeNoiseFolders: false), explained);
        Assert.Equal(19, all.Items.Count);
    }

    [Fact]
    public async Task PromptContainsOnlyRedactedLocationAndNamesEvenWhenFileIsLocked()
    {
        var file = MakeFile("ALICE-desk42/contact@example.org.txt");
        MakeFile("Users/AnotherAccount/test.txt");
        using var locked = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.None);
        var folders = new Dictionary<string, string> { ["Downloads"] = Tree, ["UserProfile"] = Root };
        var result = await new FolderTreeExporter(folders, "Alice", "Desk42").ExportAsync(Tree);
        Assert.Equal("{Downloads}", result.RedactedRootLocation);
        var item = Assert.Single(result.Items, i => i.NormalizedPath == file);
        Assert.Equal("ALICE-desk42/contact@example.org.txt", item.RelativePath);
        Assert.Contains("<USER>-<HOST>/<EMAIL>", item.RedactedRelativePath);
        Assert.Contains($"[{item.Id}] [檔案] {item.RedactedRelativePath}", result.PromptText);
        foreach (var sensitive in new[] { "Alice", "Desk42", "contact@", "AnotherAccount", "private file contents", ":/" })
            Assert.DoesNotContain(sensitive, result.PromptText, StringComparison.OrdinalIgnoreCase);
        var unknown = await new FolderTreeExporter(new Dictionary<string, string>(), "Alice", "Desk42").ExportAsync(Tree);
        Assert.DoesNotContain(":/", unknown.PromptText);
        Assert.DoesNotContain(NormalizePath(Root)!, unknown.PromptText);
    }

    [Fact]
    public async Task JunctionCannotBeAnExportRootChildImportTargetOrChangedAncestor()
    {
        var path = MakeFile("link/inside.txt");
        var link = Path.Combine(Tree, "link");
        var target = Path.Combine(Root, "real");
        var exporter = new FolderTreeExporter();
        var session = await exporter.ExportAsync(Tree);
        const string json = """[{"id":1,"summary":"folder"},{"id":2,"summary":"file"}]""";
        var preview = await _import.PreviewImportAsync(Tree, json, session, Notes);
        Assert.Equal(2, preview.NewCount);
        Directory.Move(link, target);
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
            { RedirectStandardOutput = true, CreateNoWindow = true })!;
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        try
        {
            var result = await exporter.ExportAsync(Tree);
            Assert.Empty(result.Items);
            Assert.Equal(1, result.SkippedReparseCount);
            await Assert.ThrowsAsync<IOException>(() => exporter.ExportAsync(link));
            var byId = await _import.PreviewImportAsync(Tree, json, session, Notes);
            var byPath = await _import.PreviewImportAsync(Tree,
                """[{"path":"link","summary":"folder"},{"path":"link/inside.txt","summary":"file"}]""", null, Notes);
            Assert.All(byId.Items.Concat(byPath.Items), i => Assert.Equal(BatchAiImportStatus.SecurityBlocked, i.Status));
            var saved = await _import.CommitImportAsync(preview, Notes, Mode, "", "", "");
            Assert.Equal(0, saved.SavedCount);
            Assert.Null(await Notes.GetAiRecordByPathAsync(path));
        }
        finally { Directory.Delete(link); }
    }

    [Theory]
    [InlineData("""{"items":[{"path":"./a/b","summary":"ok"}]}""")]
    [InlineData("""[{"relative_path":"a\\b","description":"ok"}]""")]
    [InlineData("""回覆如下 [{"rel_path":"/a/b","explanation":"ok"}] 以上""")]
    [InlineData("```json\nnot json\n```\n其他文字\n```json\n[{\"name\":\"a/b\",\"purpose\":\"ok\"}]\n```")]
    [InlineData("說明\n```json\n{\"items\":[{\"path\":\"a/b\",\"note\":\"ok\"}]}\n```\n完成")]
    public async Task RecognizesEnvelopesAndFieldAliasesWithoutSession(string response)
    {
        var path = MakeFile("a/b");
        var preview = await _import.PreviewImportAsync(Tree, response, null, Notes);
        Assert.Null(preview.ParseError);
        var item = Assert.Single(preview.Items);
        Assert.Equal(BatchAiImportStatus.ReadyNew, item.Status);
        Assert.Equal((path, "ok"), (item.TargetNormalizedPath, item.Summary));
    }

    [Theory]
    [InlineData("沒有結果")]
    [InlineData("{\"items\":{}}")]
    [InlineData("{\"items\":[{\"summary\":\"ok\"}]")]
    public async Task MalformedResponseCannotBecomeAPartialImport(string response)
    {
        var preview = await _import.PreviewImportAsync(Tree, response, null, Notes);
        Assert.NotNull(preview.ParseError);
        Assert.Empty(preview.Items);
    }

    [Fact]
    public async Task RejectsConflictingIdAndPathAndResolvesMaskedPathsWithoutId()
    {
        var first = MakeFile("A/report.txt");
        var second = MakeFile("B/report.txt");
        var exported = await new FolderTreeExporter(null, "report").ExportAsync(Tree);
        var session = exported with { Items = [
            exported.Items.Single(i => i.NormalizedPath == first) with { Id = 1 },
            exported.Items.Single(i => i.NormalizedPath == second) with { Id = 2 }] };
        var preview = await _import.PreviewImportAsync(Tree, """
            [{"id":1,"path":"B/report.txt","summary":"wrong"},
             {"path":"./b/<USER>.txt","summary":"right"}]
            """, session, Notes);
        Assert.Equal(BatchAiImportStatus.UnmatchedPath, preview.Items[0].Status);
        Assert.Null(preview.Items[0].TargetNormalizedPath);
        Assert.Equal(BatchAiImportStatus.ReadyNew, preview.Items[1].Status);
        Assert.Equal(second, preview.Items[1].TargetNormalizedPath);
        Assert.Equal("B/report.txt", preview.Items[1].TargetRelativePath);
        await _import.CommitImportAsync(preview, Notes, Mode, "", "", "");
        Assert.Null(await Notes.GetAiRecordByPathAsync(first));
        Assert.Equal("right", (await Notes.GetAiRecordByPathAsync(second))?.ResponseText);
        foreach (var json in new[] { """[{"id":1,"summary":"ok"}]""",
            """[{"id":1,"path":"/A/<USER>.txt","summary":"ok"}]""",
            """[{"id":1,"path":"./a/REPORT.txt","summary":"ok"}]""" })
        {
            var item = Assert.Single((await _import.PreviewImportAsync(Tree, json, session, Notes)).Items);
            Assert.Equal("A/report.txt", item.TargetRelativePath);
        }
    }

    [Fact]
    public async Task AmbiguousMaskedPathMustHaveId()
    {
        MakeFile("first@example.com");
        MakeFile("second@example.com");
        var session = await new FolderTreeExporter().ExportAsync(Tree);
        var preview = await _import.PreviewImportAsync(Tree, """[{"path":"<EMAIL>","summary":"wrong"}]""", session, Notes);
        Assert.Equal(BatchAiImportStatus.UnmatchedPath, Assert.Single(preview.Items).Status);
    }

    [Fact]
    public async Task MatchingSessionIdWinsAndFirstValidSummaryPerPathIsKept()
    {
        var file = MakeFile("Alice.txt");
        var session = await new FolderTreeExporter(null, "Alice").ExportAsync(Tree);
        var preview = await _import.PreviewImportAsync(Tree, """
            [{"id":1,"summary":" "},{"id":"1","path":"<USER>.txt","summary":"first"},
             {"path":"ALICE.txt","summary":"second"},{"path":"gone","summary":"unmatched"},false]
            """, session, Notes);
        Assert.Equal(1, preview.NewCount);
        Assert.Equal(1, preview.UnmatchedCount);
        Assert.Equal(2, preview.InvalidCount);
        var ready = Assert.Single(preview.Items, i => i.Status == BatchAiImportStatus.ReadyNew);
        Assert.Equal((file, "first"), (ready.TargetNormalizedPath, ready.Summary));
        var other = Directory.CreateDirectory(Path.Combine(Root, "other")).FullName;
        var mismatch = await _import.PreviewImportAsync(other, """[{"id":1,"summary":"bad"}]""", session, Notes);
        Assert.Equal(0, mismatch.NewCount);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("C:/Windows/win.ini")]
    [InlineData("//server/share")]
    [InlineData(@"\\server\share")]
    [InlineData("a/../ok")]
    [InlineData("ok:stream")]
    [InlineData("ok\u0000")]
    [InlineData(".. /outside.txt")]
    public async Task BlocksUnsafePaths(string path)
    {
        MakeFile("ok");
        var json = JsonSerializer.Serialize(new[] { new { path, summary = "bad" } });
        var preview = await _import.PreviewImportAsync(Tree, json, null, Notes);
        Assert.Equal(BatchAiImportStatus.SecurityBlocked, Assert.Single(preview.Items).Status);
        Assert.Equal(0, (await _import.CommitImportAsync(preview, Notes, Mode, "", "", "")).SavedCount);
    }

    [Fact]
    public async Task SecretBlocksWholePreviewAndCommitEvenIfItAppearsOnlyInPromptOrDecodedSummary()
    {
        var path = MakeFile("ok");
        const string secret = "dummy-token";
        const string json = """[{"path":"ok","summary":"dummy-\u0074oken"}]""";
        foreach (var input in new[] { secret + json, json })
        {
            var blocked = await _import.PreviewImportAsync(Tree, input, null, Notes, secretToBlock: secret);
            Assert.NotNull(blocked.ParseError);
            Assert.DoesNotContain(secret, blocked.ParseError);
            Assert.Empty(blocked.Items);
        }
        var preview = await _import.PreviewImportAsync(Tree, json, null, Notes);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _import.CommitImportAsync(preview, Notes, Mode, "", "", "", secret));
        var clean = await _import.PreviewImportAsync(Tree, """[{"path":"ok","summary":"safe"}]""", null, Notes);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _import.CommitImportAsync(clean, Notes, Mode, "", "", secret, secret));
        Assert.Null(await Notes.GetAiRecordByPathAsync(path));
    }

    [Fact]
    public async Task ImportRespectsOverwriteAndLeavesNoteTagsAndIdentityIntact()
    {
        var file = MakeFile("folder/file");
        var folder = NormalizePath(Tree + "/folder")!;
        var note = await Notes.UpsertNoteAsync(folder, AtlasItemType.Folder, "private", ["one", "two"]);
        await Notes.SaveAiRecordAsync(folder, AtlasItemType.Folder, Mode, "", "", "", "before");
        const string json = """[{"path":"folder","summary":"after"},{"path":"folder/file","summary":"new"}]""";
        var preview = await _import.PreviewImportAsync(Tree, json, null, Notes);
        Assert.Equal((1, 1, 0), (preview.NewCount, preview.SkippedCount, preview.OverwriteCount));
        Assert.Equal("before", preview.Items[0].ExistingAiSummary);
        var first = await _import.CommitImportAsync(preview, Notes, Mode, "", "", "");
        Assert.Equal((1, 0, 1), (first.SavedCount, first.OverwrittenCount, first.SkippedCount));
        Assert.Equal("before", (await Notes.GetAiRecordByPathAsync(folder))!.ResponseText);
        var overwrite = await _import.PreviewImportAsync(Tree, json, null, Notes, overwriteExisting: true);
        Assert.Equal(2, overwrite.OverwriteCount);
        var result = await _import.CommitImportAsync(overwrite, Notes, Mode, "demo", "model", "prompt");
        Assert.Equal((2, 2), (result.SavedCount, result.OverwrittenCount));
        Assert.Equal([PathKey(folder), PathKey(file)], result.SavedPathKeys);
        var records = await Notes.GetAiRecordsByPathsAsync([folder, file]);
        Assert.Equal("after", records[PathKey(folder)].ResponseText);
        Assert.Equal("new", records[PathKey(file)].ResponseText);
        Assert.All(records.Values, r =>
        {
            Assert.Equal((Mode, "demo", "model"), (r.SourceMode, r.ProviderLabel, r.ModelName));
            Assert.False(string.IsNullOrWhiteSpace(r.PromptText));
            Assert.NotEqual("prompt", r.PromptText);
        });
        var after = Assert.Single(await Notes.GetAllNotedItemsAsync());
        Assert.Equal(note!.Tags, after.Tags);
        Assert.Equal(note, after with { Tags = note.Tags });
    }

    [Fact]
    public async Task MasksInternationalEmailAndRuleHintsAndNeverEntersOfflineFolders()
    {
        var file = MakeFile("聯絡人@範例.台灣.txt");
        var offline = Path.Combine(Tree, "offline");
        MakeFile("offline/never-visible");
        File.SetAttributes(offline, File.GetAttributes(offline) | FileAttributes.Offline);
        var hints = new Dictionary<string, string> { [PathKey(file)] = "Desk42-Alice" };
        var result = await new FolderTreeExporter(null, "Alice", "Desk42").ExportAsync(Tree, knownRuleNames: hints);
        Assert.DoesNotContain("聯絡人", result.PromptText);
        Assert.DoesNotContain("@範例", result.PromptText);
        Assert.Contains("<HOST>-<USER>", result.PromptText);
        Assert.DoesNotContain("never-visible", result.PromptText);
        Assert.True(Assert.Single(result.Items, i => i.DisplayName == "offline").IsCloudPlaceholder);
    }

    [Fact]
    public async Task InvalidUnicodeInOneRowDoesNotLoseOtherValidRows()
    {
        MakeFile("ok");
        var preview = await _import.PreviewImportAsync(Tree,
            """[{"path":"ok","summary":"\uDEAD"},{"path":"ok","summary":"valid"}]""", null, Notes);
        Assert.Equal((1, 1), (preview.InvalidCount, preview.NewCount));
    }

    [Fact]
    public async Task NeverOverwritesAnExplanationAddedAfterPreviewWithoutConsent()
    {
        var file = MakeFile("ok");
        var preview = await _import.PreviewImportAsync(Tree, """[{"path":"ok","summary":"new"}]""", null, Notes);
        await Notes.SaveAiRecordAsync(file, AtlasItemType.File, Mode, "", "", "", "added after preview");
        var result = await _import.CommitImportAsync(preview, Notes, Mode, "", "", "");
        Assert.Equal((0, 1), (result.SavedCount, result.SkippedCount));
        Assert.Equal("added after preview", (await Notes.GetAiRecordByPathAsync(file))!.ResponseText);
    }

    [Fact]
    public async Task JsonStringCanContainMarkdownFencesAndProseCanReferenceAnId()
    {
        MakeFile("ok");
        var preview = await _import.PreviewImportAsync(Tree,
            """以下是說明 {"items":[{"path":"ok","summary":"Markdown ``` 區塊"}]} 請查看 [1]""", null, Notes);
        Assert.Equal("Markdown ``` 區塊", Assert.Single(preview.Items).Summary);
    }

    [Theory]
    [InlineData(@"\ok")]
    [InlineData("a..b")]
    public async Task RejectsRootedWindowsPathsAndDoubleDotsEvenIfMatchingNamesExist(string raw)
    {
        MakeFile("ok");
        MakeFile("a..b");
        var json = JsonSerializer.Serialize(new[] { new { path = raw, summary = "bad" } });
        var preview = await _import.PreviewImportAsync(Tree, json, null, Notes);
        Assert.Equal(BatchAiImportStatus.SecurityBlocked, Assert.Single(preview.Items).Status);
    }

    [Fact]
    public async Task BatchConflictReturnsOnlyInsertedRecordsWithoutOverwriting()
    {
        var path = MakeFile("first");
        var other = MakeFile("other");
        var original = await new SqliteNoteRepository(Database)
            .SaveAiRecordAsync(path, AtlasItemType.File, Mode, "", "", "", "keep");
        IAiRecordRepository repository = Notes;
        var saved = await repository.SaveAiRecordsBatchAsync(
            [new(path, AtlasItemType.File, "bad"), new(other, AtlasItemType.File, "added")],
            Mode, "", "", "", overwriteExisting: false);
        Assert.Equal(PathKey(other), Assert.Single(saved).PathKey);
        Assert.Equal(original, await Notes.GetAiRecordByPathAsync(path));
    }

    [Fact]
    public async Task MixedBatchProtectsNewRowsAndStoresOnlyCompactContext()
    {
        var first = MakeFile("first");
        var second = MakeFile("second");
        var third = MakeFile("someone@example.com");
        await Notes.SaveAiRecordAsync(second, AtlasItemType.File, Mode, "", "", "", "old");
        var preview = await _import.PreviewImportAsync(Tree, """
            [{"path":"first","summary":"wrong"},{"path":"second","summary":"overwrite"},
             {"path":"someone@example.com","summary":"added"}]
            """, null, Notes, overwriteExisting: true);
        Assert.Equal((2, 1), (preview.NewCount, preview.OverwriteCount));
        var original = await new SqliteNoteRepository(Database)
            .SaveAiRecordAsync(first, AtlasItemType.File, Mode, "", "", "", "keep");
        var result = await _import.CommitImportAsync(preview, Notes, Mode, "", "",
            "unrelated.txt" + new string('x', 100000));
        Assert.Equal((2, 1, 1), (result.SavedCount, result.OverwrittenCount, result.SkippedCount));
        Assert.Equal([PathKey(second), PathKey(third)], result.SavedPathKeys);
        Assert.Equal(original, await Notes.GetAiRecordByPathAsync(first));
        Assert.Equal("overwrite", (await Notes.GetAiRecordByPathAsync(second))?.ResponseText);
        var prompt = (await Notes.GetAiRecordByPathAsync(third))!.PromptText;
        Assert.InRange(prompt.Length, 1, 256);
        Assert.DoesNotContain("unrelated.txt", prompt);
        Assert.DoesNotContain("someone", prompt);
        Assert.DoesNotContain(Root, prompt);
    }

    [Fact]
    public async Task FailedBatchRollsBackEarlierWrites()
    {
        var file = MakeFile("ok");
        await Assert.ThrowsAsync<ArgumentException>(() => Notes.SaveAiRecordsBatchAsync(
            [new(file, AtlasItemType.File, "first"), new(Tree, AtlasItemType.Folder, " ")], Mode, "", "", ""));
        Assert.Null(await Notes.GetAiRecordByPathAsync(file));
    }
}
