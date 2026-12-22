using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using FolderAtlas.Cli;
using FolderAtlas.Core.Probe;
using FolderAtlas.Core.Storage;
using FolderAtlas.Core.Win32;

namespace FolderAtlas.Core.Tests;

public class CliTests : RepositoryTest
{
    private readonly string _rules;
    private readonly Dictionary<string, string> _folders;

    private sealed record Result(int Code, string Out, string Error)
    {
        public JsonElement Json => JsonDocument.Parse(Out).RootElement;
    }

    public CliTests()
    {
        _folders = new() { ["Downloads"] = WindowsPathHelper.NormalizePath(Root)! };
        _rules = Path.Combine(Root, "rules.json.gz");
        using var gzip = new GZipStream(File.Create(_rules), CompressionLevel.Fastest);
        gzip.Write(Encoding.UTF8.GetBytes("""
            {"schema":1,"revision":7,"rules":[{"id":"test.cache","match":{"paths":["**/快取"]},
            "facts":{"required_by":"program","user_data":"unknown","recovery":"unknown"},
            "text":{"name":"測試快取","purpose":"暫存資料","if_deleted":"會重建","advice":"保留"}}]}
            """));
    }

    private async Task<Result> RunWith(string stdin, params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var runner = new CliRunner(output, error, new StringReader(stdin), _folders, new LocalProbeService([], _folders));
        var code = await runner.RunAsync(["--db", Database, "--rules", _rules, .. args]);
        return new(code, output.ToString(), error.ToString());
    }

    private Task<Result> Run(params string[] args) => RunWith("", args);

    private async Task<Result> Ok(params string[] args)
    {
        var result = await Run(args);
        Assert.Equal("", result.Error);
        Assert.Equal(0, result.Code);
        return result;
    }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(Root, name)).FullName;

    private string NewFile(string name, string content = "")
    {
        var path = Path.Combine(Root, name);
        File.WriteAllText(path, content);
        return path;
    }

    private static string[] Names(JsonElement items) =>
        items.EnumerateArray().Select(item => item.GetProperty("name").GetString()!).ToArray();

    [Fact]
    public async Task InspectFileWithoutOpeningIt()
    {
        var file = NewFile("報告.txt", "private-content");
        await Notes.UpsertNoteAsync(file, AtlasItemType.File, "年度報告", ["重要"]);
        await Notes.SaveAiRecordAsync(file, AtlasItemType.File, AiSourceMode.ManualPaste, "p", "", "", "文字檔");
        using var locked = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = await Ok("inspect", file);
        var item = result.Json;
        Assert.Equal(WindowsPathHelper.NormalizePath(file), item.GetProperty("path").GetString());
        Assert.Equal("file", item.GetProperty("type").GetString());
        Assert.Equal("personalClutter", item.GetProperty("zone").GetString());
        Assert.Equal("white", item.GetProperty("light").GetString());
        Assert.Equal("FILE_NO_RULE", item.GetProperty("reasonCode").GetString());
        Assert.False(item.GetProperty("isReparsePoint").GetBoolean());
        Assert.False(item.GetProperty("isCloudPlaceholder").GetBoolean());
        Assert.Equal("文字檔", item.GetProperty("aiRecord").GetProperty("text").GetString());
        // Chinese stays readable and the default output is a single line.
        Assert.Contains("\"note\":\"年度報告\",\"tags\":[\"重要\"]", result.Out);
        Assert.DoesNotContain("\\u", result.Out);
        Assert.DoesNotContain("private-content", result.Out);
        Assert.DoesNotContain('\n', result.Out.TrimEnd());
        Assert.Contains('\n', (await Ok("inspect", file, "--pretty")).Out.TrimEnd());
    }

    [Fact]
    public async Task InspectFolderHonorsSelfAndLimit()
    {
        var folder = Folder("快取");
        Directory.CreateDirectory(Path.Combine(folder, "a", "nested"));
        for (var i = 0; i < 3; i++) NewFile($"快取/{i}.txt");
        await Notes.SaveAiRecordAsync(Path.Combine(folder, "a"), AtlasItemType.Folder, AiSourceMode.ManualPaste, "", "", "", new('長', 500));

        var all = (await Ok("inspect", folder)).Json;
        Assert.Equal("red", all.GetProperty("target").GetProperty("light").GetString());
        Assert.Equal("會重建", all.GetProperty("target").GetProperty("rule").GetProperty("ifDeleted").GetString());
        Assert.Equal(["a", "0.txt", "1.txt", "2.txt"], Names(all.GetProperty("children")));
        Assert.False(all.GetProperty("truncated").GetBoolean());
        var brief = all.GetProperty("children")[0].GetProperty("aiRecord");
        Assert.True(brief.GetProperty("textTruncated").GetBoolean());
        Assert.Equal(201, brief.GetProperty("text").GetString()!.Length);

        var some = (await Ok("inspect", folder, "--limit", "2")).Json;
        Assert.Equal(2, some.GetProperty("children").GetArrayLength());
        Assert.Equal(4, some.GetProperty("totalCount").GetInt32());
        Assert.True(some.GetProperty("truncated").GetBoolean());

        var self = (await Ok("--self", "inspect", folder)).Json;
        Assert.Equal("test.cache", self.GetProperty("rule").GetProperty("id").GetString());
        Assert.False(self.TryGetProperty("children", out _));
        Assert.Equal(Names(all.GetProperty("children")), Names((await Ok("inspect", folder + "\"")).Json.GetProperty("children")));
    }

    [Fact]
    public async Task InspectNeverFollowsJunctions()
    {
        var target = Folder("real");
        NewFile("real/hidden.txt");
        var link = Path.Combine(Root, "link");
        using (var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
               { RedirectStandardOutput = true, CreateNoWindow = true })!)
        {
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }
        try
        {
            var result = await Ok("inspect", link);
            Assert.Equal("reparsePoint", result.Json.GetProperty("skippedReason").GetString());
            Assert.True(result.Json.GetProperty("target").GetProperty("isReparsePoint").GetBoolean());
            Assert.False(result.Json.TryGetProperty("children", out _));
            Assert.DoesNotContain("hidden", result.Out);
            Assert.DoesNotContain("hidden", (await Ok("prompt", link)).Out);
            Assert.Equal(1, (await Run("inspect", Path.Combine(link, "hidden.txt"))).Code);
        }
        finally { Directory.Delete(link); } // Recursive cleanup cannot remove a junction.
    }

    [Fact]
    public async Task SearchByTextTagMissingOrEverything()
    {
        var kept = NewFile("kept.txt");
        var gone = NewFile("gone.txt");
        await Notes.UpsertNoteAsync(kept, AtlasItemType.File, "專案 計畫", ["工作"]);
        await Notes.UpsertNoteAsync(gone, AtlasItemType.File, "舊資料", ["封存"]);
        File.Delete(gone);

        async Task<string[]> Find(params string[] args) => Names((await Ok(["search", .. args])).Json.GetProperty("items"));
        Assert.Equal(["kept.txt"], await Find("計畫"));
        Assert.Equal(["kept.txt"], await Find("專案", "計畫"));
        Assert.Equal(["gone.txt"], await Find("--tag", "封存"));
        Assert.Equal(["gone.txt", "kept.txt"], (await Find()).Order());
        Assert.Equal(["gone.txt"], await Find("--missing"));
        Assert.Empty(await Find("計畫", "--missing"));

        var missing = (await Ok("search", "--missing")).Json.GetProperty("items")[0];
        Assert.True(missing.GetProperty("isMissing").GetBoolean());
        var limited = (await Ok("search", "--limit=1")).Json;
        Assert.Equal(1, limited.GetProperty("items").GetArrayLength());
        Assert.Equal(2, limited.GetProperty("totalCount").GetInt32());
        Assert.True(limited.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task HotspotsReportFoldersRulesAndTags()
    {
        await Notes.UpsertNoteAsync(NewFile("a"), AtlasItemType.File, "", ["工作", "重要"]);
        await Notes.UpsertNoteAsync(NewFile("b"), AtlasItemType.File, "", ["工作"]);
        var json = (await Ok("hotspots")).Json;
        Assert.Equal(_folders["Downloads"], json.GetProperty("knownFolders").GetProperty("Downloads").GetString());
        var rules = json.GetProperty("rules");
        Assert.True(rules.GetProperty("loaded").GetBoolean());
        Assert.Equal(1, rules.GetProperty("count").GetInt32());
        Assert.Equal(7, rules.GetProperty("revision").GetInt32());
        Assert.Equal(_rules, rules.GetProperty("sourcePath").GetString());
        Assert.Equal(Database, json.GetProperty("database").GetString());
        Assert.Equal("工作", json.GetProperty("tags")[0].GetProperty("tag").GetString());
        Assert.Equal(2, json.GetProperty("tags")[0].GetProperty("count").GetInt32());

        File.WriteAllText(_rules, "broken");
        var broken = (await Ok("hotspots")).Json.GetProperty("rules");
        Assert.False(broken.GetProperty("loaded").GetBoolean());
        Assert.NotEmpty(broken.GetProperty("error").GetString()!);
        // Other commands keep working but say that rule data is unavailable.
        var search = await Run("search");
        Assert.Equal(0, search.Code);
        Assert.Contains("提醒", search.Error);
    }

    [Fact]
    public async Task NoteSetKeepsOmittedFieldsAndAppends()
    {
        var file = NewFile("note.txt");
        Assert.False((await Ok("note", "get", file)).Json.GetProperty("found").GetBoolean());
        await Ok("note", "set", file, "--text", "第一行", "--tags", "工作, 重要，工作");
        await Ok("note", "set", file, "--tags", "封存");
        var note = await Notes.GetNoteByPathAsync(file);
        Assert.Equal("第一行", note!.NoteText);
        Assert.Equal(["封存"], note.Tags);
        await Ok("note", "set", file, "--text=--第二行", "--append");
        note = await Notes.GetNoteByPathAsync(file);
        Assert.Equal("第一行\n--第二行", note!.NoteText);
        Assert.Equal(["封存"], note.Tags);

        var piped = await RunWith("\uFEFF多行「中文」\r\n第二行 \"引號\"\r\n", "note", "set", file, "--stdin");
        Assert.Equal(0, piped.Code);
        Assert.Equal("多行「中文」\r\n第二行 \"引號\"", piped.Json.GetProperty("note").GetString());
        // An empty pipe is treated as a failed producer, not as a request to erase the note.
        Assert.Equal(2, (await RunWith("\r\n", "note", "set", file, "--stdin")).Code);
        Assert.StartsWith("多行", (await Ok("note", "get", file)).Json.GetProperty("note").GetString());
    }

    [Fact]
    public async Task NoteTypeComesFromDiskThenRecordThenOption()
    {
        var folder = Folder("dir");
        await Ok("note", "set", folder, "--text", "x", "--type", "file");
        Assert.Equal(AtlasItemType.Folder, (await Notes.GetNoteByPathAsync(folder))!.ItemType);
        Directory.Delete(folder);
        await Ok("note", "set", folder, "--text", "y");
        Assert.Equal(AtlasItemType.Folder, (await Notes.GetNoteByPathAsync(folder))!.ItemType);
        Assert.Equal("missing", (await Ok("inspect", folder)).Json.GetProperty("skippedReason").GetString());

        var absent = Path.Combine(Root, "absent");
        Assert.Equal(2, (await Run("note", "set", absent, "--text", "x")).Code);
        Assert.Null(await Notes.GetNoteByPathAsync(absent));
        await Ok("note", "set", absent, "--text", "x", "--type", "folder");
        Assert.Equal(AtlasItemType.Folder, (await Notes.GetNoteByPathAsync(absent))!.ItemType);
    }

    [Fact]
    public async Task NotesAndAiRecordsStayIsolated()
    {
        var file = NewFile("both.txt");
        await Ok("note", "set", file, "--text", "我的備註", "--tags", "工作");
        var before = await Notes.GetNoteByPathAsync(file);
        await Ok("ai-record", "save", file, "--text", "初版");
        var record = await Notes.GetAiRecordByPathAsync(file);
        Assert.Equal((AiSourceMode.ManualPaste, "Agent / CLI"), (record!.SourceMode, record.ProviderLabel));

        var saved = await RunWith("AI 說明\n第二行\n", "ai-record", "save", file, "--stdin",
            "--provider", "Codex", "--model", "demo", "--prompt", "這是什麼？");
        Assert.Equal(0, saved.Code);
        var after = await Notes.GetNoteByPathAsync(file);
        Assert.Equal((before!.NoteText, before.UpdatedAt), (after!.NoteText, after.UpdatedAt));
        Assert.Equal(before.Tags, after.Tags);
        var json = (await Ok("ai-record", "get", file)).Json;
        Assert.Equal("AI 說明\n第二行", json.GetProperty("text").GetString());
        Assert.Equal("Codex", json.GetProperty("provider").GetString());
        Assert.Equal("demo", json.GetProperty("model").GetString());
        Assert.Equal("這是什麼？", json.GetProperty("prompt").GetString());
        Assert.Equal("white", (await Ok("inspect", file)).Json.GetProperty("light").GetString());

        Assert.True((await Ok("note", "clear", file)).Json.GetProperty("cleared").GetBoolean());
        Assert.Null(await Notes.GetNoteByPathAsync(file));
        Assert.Equal("AI 說明\n第二行", (await Notes.GetAiRecordByPathAsync(file))!.ResponseText);

        await Ok("note", "set", file, "--text", "新備註");
        Assert.True((await Ok("ai-record", "delete", file)).Json.GetProperty("deleted").GetBoolean());
        Assert.False((await Ok("ai-record", "get", file)).Json.GetProperty("found").GetBoolean());
        Assert.Equal("新備註", (await Notes.GetNoteByPathAsync(file))!.NoteText);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task MissingAiRecordCanBeUpdatedWithoutType()
    {
        var absent = Path.Combine(Root, "absent");
        Assert.Equal(2, (await Run("ai-record", "save", absent, "--text", "x")).Code);
        await Ok("ai-record", "save", absent, "--text", "x", "--type", "folder");
        await Ok("ai-record", "save", absent, "--text", "y");
        Assert.Equal("y", (await Notes.GetAiRecordByPathAsync(absent))!.ResponseText);
    }

    [Fact]
    public async Task PromptIsDeidentifiedAndLeavesOutNotes()
    {
        var file = NewFile($"{Environment.UserName}-計畫.txt", "private-content");
        await Notes.UpsertNoteAsync(file, AtlasItemType.File, "secret-note", ["secret-tag"]);
        var text = (await Ok("prompt", file)).Out;
        Assert.Contains("檔案名稱：<USER>-計畫.txt", text);
        Assert.Contains("位置：{Downloads}/<USER>-計畫.txt", text);
        Assert.DoesNotContain("secret", text);
        Assert.DoesNotContain("private-content", text);

        var json = await Ok("prompt", file, "--json");
        Assert.Equal(text.TrimEnd(), json.Json.GetProperty("prompt").GetString());
        Assert.DoesNotContain(_folders["Downloads"], json.Out);

        var folder = Folder("project");
        NewFile("project/child.txt");
        Assert.Contains("第一層項目範例：child.txt", (await Ok("prompt", folder)).Out);
    }

    [Fact]
    public async Task HelpListsEveryCommand()
    {
        foreach (var flag in new[] { "-h", "--help" })
        {
            var help = (await Ok("inspect", flag)).Out;
            foreach (var command in new[] { "inspect", "search", "hotspots", "note", "ai-record", "prompt", "--db", "--rules" })
                Assert.Contains(command, help);
        }
    }

    [Theory]
    [InlineData()]
    [InlineData("unknown")]
    [InlineData("note")]
    [InlineData("note", "remove", "C:/x")]
    [InlineData("inspect")]
    [InlineData("inspect", "C:/a", "C:/b")]
    [InlineData("inspect", "")]
    [InlineData("inspect", @"\\server\share")]
    [InlineData("inspect", "C:/dir\" --limit 5")]
    [InlineData("inspect", "C:/a", "--limit", "0")]
    [InlineData("inspect", "C:/a", "--limit", "many")]
    [InlineData("inspect", "C:/a", "--tag", "x")]
    [InlineData("inspect", "C:/a", "--nope")]
    [InlineData("hotspots", "extra")]
    [InlineData("note", "set", "C:/a")]
    [InlineData("note", "set", "C:/a", "--text")]
    [InlineData("note", "set", "C:/a", "--text", "--append")]
    [InlineData("note", "set", "C:/a", "--append", "--tags", "x")]
    [InlineData("note", "set", "C:/a", "--text", "x", "--stdin")]
    [InlineData("note", "set", "C:/a", "--text", "x", "--type", "link")]
    [InlineData("ai-record", "save", "C:/a", "--text", " ")]
    public async Task BadArgumentsReturnTwo(params string[] args)
    {
        var result = await Run(args);
        Assert.Equal(2, result.Code);
        Assert.Equal("", result.Out);
        Assert.StartsWith("參數錯誤", result.Error);
    }

    [Fact]
    public async Task RuntimeErrorsReturnOne()
    {
        foreach (var command in new[] { "inspect", "prompt" })
        {
            var result = await Run(command, Path.Combine(Root, "absent"));
            Assert.Equal(1, result.Code);
            Assert.Equal("", result.Out);
            Assert.Contains("找不到", result.Error);
        }
        var corrupt = NewFile("corrupt.bin", new string('x', 4096));
        Assert.Equal(1, (await Run("search", "--db", corrupt)).Code);
    }
}
