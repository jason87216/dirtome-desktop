using FolderAtlas.App.Services;
using FolderAtlas.App.ViewModels;
using FolderAtlas.Core.Probe;
using FolderAtlas.Core.Rules;
using FolderAtlas.Core.Services;
using FolderAtlas.Core.Storage;
using FolderAtlas.Core.Win32;

namespace FolderAtlas.Core.Tests;

public class ViewModelTests : RepositoryTest
{
    private static AtlasEntryViewModel Entry(string path) => new(new AtlasItemSnapshot(path, "示例", AtlasItemType.File,
        BrowseZone.PersonalClutter, new FileMetadata(0), new(path, SafetyLight.White, "FILE_NO_RULE"), null, null, false));

    private sealed class TestShell : IPlatformShellService
    {
        public string? PickFolder() => null;
        public string? PickFile() => null;
        public void OpenInExplorer(string path, bool selectFile) => throw new NotSupportedException();
        public void OpenSource(string url) => throw new NotSupportedException();
    }

    [Fact]
    public async Task SwitchingKeepsEachDraftWithItsOwnPath()
    {
        var editor = new InspectorViewModel(Notes, () => { }, _ => { }, _ => { });
        var first = Entry("D:/a");
        var second = Entry("D:/b");
        editor.Attach(first);
        editor.NoteText = "第一份";
        editor.ToggleTagCommand.Execute("重要");
        editor.Attach(second);
        editor.NoteText = "第二份";
        editor.NewTag = " 草稿 ";
        editor.AddTagCommand.Execute(null);
        editor.ToggleTagCommand.Execute("工作");
        editor.ToggleTagCommand.Execute("工作");
        editor.Attach(first);
        editor.NoteText = "第一份修正";
        Assert.True(await editor.FlushAsync());
        Assert.False(editor.HasPendingChanges);
        var a = await Notes.GetNoteByPathAsync(first.Path);
        var b = await Notes.GetNoteByPathAsync(second.Path);
        Assert.Equal("第一份修正", a?.NoteText);
        Assert.Equal("第二份", b?.NoteText);
        Assert.Equal("重要", Assert.Single(a!.Tags));
        Assert.Equal("草稿", Assert.Single(b!.Tags));
    }

    [Fact]
    public async Task FailedSaveCanRetryWithoutLosingDraft()
    {
        var editor = new InspectorViewModel(Notes, () => { }, _ => { }, _ => { });
        editor.Attach(Entry("D:/a"));
        var backup = Database + ".backup";
        File.Move(Database, backup);
        editor.NoteText = "保留";
        Assert.False(await editor.FlushAsync());
        Assert.True(editor.HasPendingChanges);
        File.Move(backup, Database, overwrite: true);
        Assert.True(await editor.FlushAsync());
        Assert.Equal("保留", (await Notes.GetNoteByPathAsync("D:/a"))?.NoteText);
    }

    [Fact]
    public async Task DebouncePersistsLatestText()
    {
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var editor = new InspectorViewModel(Notes, () => saved.TrySetResult(), _ => { }, _ => { });
        editor.Attach(Entry("D:/b"));
        editor.NoteText = "draft";
        editor.NoteText = "final";
        Assert.False(saved.Task.IsCompleted);
        await saved.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("final", (await Notes.GetNoteByPathAsync("D:/b"))?.NoteText);
    }

    [Fact]
    public async Task SearchReplacesStaleRequestsAndPreservesFolderContext()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Root, "empty")).FullName;
        var folders = new Dictionary<string, string> { ["Downloads"] = dir };
        var browser = new FolderBrowserService(Notes, folders, [], new LocalProbeService([], folders));
        await Notes.UpsertNoteAsync("D:/file", AtlasItemType.File, "report", ["draft"]);
        var model = new MainViewModel(browser, Notes, new TestShell(), folders);
        await model.InitializeAsync();
        Assert.Empty(model.Entries);
        Assert.Equal("empty", model.Breadcrumbs.Last().Title);
        var results = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == "IsBusy" && !model.IsBusy && model.CurrentView == AtlasView.Search) results.TrySetResult();
        };
        model.SearchText = "zzz";
        model.SearchText = "rep";
        await results.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("report", Assert.Single(model.Entries).NoteText);
        Assert.Equal("draft", Assert.Single(model.TagFilters).Tag);
        Assert.Equal(WindowsPathHelper.NormalizePath(dir), model.CurrentPath);
        await model.NavigateAsync(dir);
        Assert.False(model.HasFilters);
        Assert.Empty(model.Entries);
    }

    [Fact]
    public void UserErrorFormatterTranslatesRawEnglishSystemExceptions()
    {
        var denied = UserErrorFormatter.Format(new UnauthorizedAccessException("Access to the path 'C:\\Users\\defaultuser0' is denied."));
        Assert.DoesNotContain("Access to the path", denied);
        Assert.Contains("沒有權限", denied);

        var missing = UserErrorFormatter.Format(new DirectoryNotFoundException("Could not find a part of the path 'Z:\\nope'."));
        Assert.DoesNotContain("Could not find", missing);
        Assert.Contains("找不到", missing);

        var io = UserErrorFormatter.Format(new IOException("The process cannot access the file because it is being used."));
        Assert.DoesNotContain("The process cannot access", io);

        var mixed = UserErrorFormatter.Format(new IOException("The process cannot access 'C:\\Users\\報表.xlsx'."));
        Assert.DoesNotContain("The process cannot access", mixed);
        Assert.Contains("暫時無法讀取", mixed);
    }

    [Fact]
    public async Task NavigateInputSupportsQuotedFoldersFilesEnvVarsAndFriendlyErrors()
    {
        var dir = Directory.CreateDirectory(Path.Combine(Root, "AddrTest")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(dir, "Sub")).FullName;
        var file = Path.Combine(sub, "hello.txt");
        File.WriteAllText(file, "hi");
        var folders = new Dictionary<string, string> { ["Downloads"] = dir };
        var browser = new FolderBrowserService(Notes, folders, [], new LocalProbeService([], folders));
        var model = new MainViewModel(browser, Notes, new TestShell(), folders);
        await model.InitializeAsync();

        // Quoted folder path (as pasted from Explorer "Copy as path").
        Assert.True(await model.NavigateInputAsync($" \"{sub}\" "));
        Assert.Equal(WindowsPathHelper.NormalizePath(sub), model.CurrentPath);
        Assert.Null(model.ErrorMessage);

        // Quoted file path opens parent folder and selects the file.
        Assert.True(await model.NavigateInputAsync($"\"{file}\""));
        Assert.Equal(WindowsPathHelper.NormalizePath(sub), model.CurrentPath);
        Assert.Equal("hello.txt", model.SelectedEntry?.DisplayName);

        // Environment variable expansion.
        Assert.True(await model.NavigateInputAsync("%TEMP%"));
        Assert.Equal(WindowsPathHelper.NormalizePath(Path.GetTempPath()), model.CurrentPath);

        // Missing path sets friendly Chinese error and returns false.
        Assert.False(await model.NavigateInputAsync(Path.Combine(dir, "DoesNotExist")));
        Assert.Contains("找不到", model.ErrorMessage);

        // Invalid / UNC path rejected with friendly Chinese error.
        Assert.False(await model.NavigateInputAsync(@"\\server\share"));
        Assert.Contains("無法辨識", model.ErrorMessage);
    }
}
