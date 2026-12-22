using FolderAtlas.Core.Probe;
using FolderAtlas.Core.Rules;
using FolderAtlas.Core.Services;
using FolderAtlas.Core.Storage;
using FolderAtlas.Core.Win32;

namespace FolderAtlas.Core.Tests;

public class BrowserTests : RepositoryTest
{
    private static readonly Dictionary<string, string> Folders = new()
    {
        ["LocalAppData"] = "D:/Demo/AppData/Local", ["Downloads"] = "D:/Demo/Downloads",
        ["UserProfile"] = "D:/Demo", ["ProgramFiles"] = "C:/Program Files", ["Windows"] = "C:/Windows"
    };

    private static LocalProbeService Probe => new([
        new("Application One", "Acme Ltd.", "C:/Program Files/"),
        new("XYZ", "ABC", "D:/Demo/Downloads"),
        new("Bad", "XX", "D:/Demo/../fake"),
        new("Another", "Good", "D:/Tools/first"),
        new("First", "", "C:/")
    ], Folders);

    [Fact]
    public void ProbeOnlyUsesCleanLocationsOrExactLongTokens()
    {
        Assert.Null(Probe.Lookup("C:/Program Files"));
        Assert.Null(Probe.Lookup("D:/Demo/Downloads"));
        Assert.Null(Probe.Lookup("C:/"));
        Assert.Null(Probe.Lookup("D:/fake"));
        Assert.Null(Probe.Lookup("D:/XYZ"));
        Assert.Null(Probe.Lookup("D:/Acme"));
        Assert.Equal("Application One", Probe.Lookup("D:/ACME-LTD")?.DisplayName);
        Assert.Equal(new ProbeHit("install_location", "Another", "Good"), Probe.Lookup(@"d:\tools\FIRST"));
    }

    [Theory]
    [InlineData("D:/Demo/Downloads", BrowseZone.PersonalClutter)]
    [InlineData("D:/Demo", BrowseZone.PersonalClutter)]
    [InlineData("D:/Demo/AppData", BrowseZone.SystemSoftware)]
    [InlineData("d:/demo/APPDATA/local/X", BrowseZone.SystemSoftware)]
    [InlineData("C:/WindowsOld", BrowseZone.PersonalClutter)]
    [InlineData("C:/Program Files/Editor", BrowseZone.SystemSoftware)]
    public void ZoneUsesFolderBoundaries(string path, BrowseZone expected) =>
        Assert.Equal(expected, new FolderBrowserService(Notes, Folders, [], Probe).ClassifyZone(path));

    [Fact]
    public async Task BrowseOnlyImmediateEntriesAndKeepFileNotesSeparate()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Root, "browse")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(dir, "Folder")).FullName;
        Directory.CreateDirectory(Path.Combine(sub, "Nested"));
        var file = Path.Combine(dir, "File");
        File.WriteAllText(file, "");
        var rules = RuleBundleLoader.Load("""
            {"schema":1,"rules":[{"id":"test.rule","match":{"paths":["**/F*"]},
            "facts":{"required_by":"program","user_data":"unknown","recovery":"unknown"},"text":{"purpose":"用途"}}]}
            """);
        var browser = new FolderBrowserService(Notes, Folders, rules, Probe);
        await Notes.UpsertNoteAsync(file, AtlasItemType.File, "單檔", ["重要"]);
        var folderNote = await Notes.UpsertNoteAsync(sub, AtlasItemType.Folder, "個人", []);
        Assert.NotNull(folderNote?.NtfsFileId);
        Assert.Null(Win32FileMetadata.TryGetFolderIdentity(file));
        var items = await browser.BrowseAsync(dir);
        Assert.Equal(2, items.Count);
        Assert.True(items[0].CanEnter);
        Assert.Equal("用途", items[0].Evaluation.PrimaryRule?.Text.Purpose);
        Assert.Equal("個人", items[0].Note?.NoteText);
        Assert.Equal(SafetyLight.Red, items[0].Evaluation.Light);
        Assert.Equal(SafetyLight.White, items[1].Evaluation.Light);
        Assert.Equal("FILE_NO_RULE", items[1].Evaluation.ReasonCode);
        Assert.Equal("單檔", items[1].Note?.NoteText);
        Assert.Equal(2, Directory.GetFileSystemEntries(dir).Length);
        File.Delete(file);
        var missing = Assert.Single(await browser.FindNotesAsync(null, null, true));
        Assert.Equal("File", missing.DisplayName);
        Assert.True(missing.IsMissing);
    }

    [Theory]
    [InlineData(0x400, true)]
    [InlineData(0x1000, false)]
    [InlineData(0x40000, false)]
    [InlineData(0x400000, false)]
    public void BlockCloudAndReparseFolders(uint flag, bool link)
    {
        var info = new FileMetadata(flag | 0x10);
        Assert.False(info.CanEnter);
        Assert.Equal(link, info.IsReparsePoint);
        Assert.Equal(!link, info.IsCloudPlaceholder);
    }

    [Fact]
    public void KnownFoldersUseNativeResolver()
    {
        var folders = new KnownFoldersResolver().Resolve();
        Assert.Contains("Temp", folders.Keys);
        Assert.Contains("Windows", folders.Keys);
        Assert.Contains("UserProfile", folders.Keys);
    }
}
