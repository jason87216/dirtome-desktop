using FolderAtlas.Core.Ai;
using FolderAtlas.Core.Rules;
using FolderAtlas.Core.Services;
using FolderAtlas.Core.Settings;
using FolderAtlas.Core.Storage;
using FolderAtlas.Core.Win32;

namespace FolderAtlas.Core.Tests;

public class AiPrivacyTests : RepositoryTest
{
    private static AtlasItemSnapshot Snapshot(string path, uint attributes = 0)
    {
        var normalized = WindowsPathHelper.NormalizePath(path)!;
        var metadata = new FileMetadata(attributes);
        return new(normalized, WindowsPathHelper.DisplayName(normalized),
            metadata.IsDirectory ? AtlasItemType.Folder : AtlasItemType.File, BrowseZone.PersonalClutter,
            metadata, new(normalized, SafetyLight.White, "NO_RULE"), null, null, false);
    }

    [Fact]
    public async Task PromptMasksNamesAndUsesMostSpecificKnownFolderWithoutNote()
    {
        var roots = new Dictionary<string, string> { ["UserProfile"] = "D:/Users/Alice", ["Downloads"] = "D:/Users/Alice/Downloads" };
        var builder = new DeidentifiedPromptBuilder(roots, "Alice", "Desk42");
        var item = Snapshot("D:/Users/Alice/Downloads/ALICE-desk42.pdf");
        var note = await Notes.UpsertNoteAsync(item.NormalizedPath, AtlasItemType.File, "私密備註", ["私人標籤"]);
        var prompt = builder.Build(item with { Note = note });
        Assert.Contains("{Downloads}/<USER>-<HOST>.pdf", prompt);
        Assert.Contains("副檔名：.pdf", prompt);
        Assert.DoesNotContain("Alice", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Desk42", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("私密備註", prompt);
        Assert.DoesNotContain("私人標籤", prompt);
        var other = builder.Build(Snapshot("D:/Users/OtherName", 0x10));
        Assert.Contains("D:/Users/<USER>", other);
        Assert.DoesNotContain("OtherName", other);
        var common = new DeidentifiedPromptBuilder(roots, "user", "host").Build(Snapshot("D:/Users/user/host.txt"));
        Assert.Contains("D:/Users/<USER>/<HOST>.txt", common);
    }

    [Fact]
    public void PromptOnlyListsFifteenImmediateNamesAndSkipsLinksAndCloud()
    {
        var folder = Directory.CreateDirectory(Path.Combine(Root, "target")).FullName;
        var inner = Directory.CreateDirectory(Path.Combine(folder, "nested")).FullName;
        File.WriteAllText(Path.Combine(inner, "never-visible"), "");
        for (var i = 0; i < 20; i++) File.WriteAllText(Path.Combine(folder, $"child-{i}"), "private-content");
        var builder = new DeidentifiedPromptBuilder(new Dictionary<string, string> { ["Downloads"] = Root });
        var text = builder.Build(Snapshot(folder, 0x10));
        Assert.Contains("資料夾名稱：target", text);
        Assert.DoesNotContain("never-visible", text);
        Assert.DoesNotContain("private-content", text);
        Assert.Equal(15, text.Split("第一層項目範例：").Last().Split('、').Length);
        foreach (uint flag in new uint[] { 0x400, 0x1000, 0x40000, 0x400000 })
            Assert.DoesNotContain("child-", builder.Build(Snapshot(folder, 0x10 | flag)));
        var file = Path.Combine(folder, "child-1");
        using var locked = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var prompt = builder.Build(Snapshot(file));
        Assert.Contains("檔案名稱：child-1", prompt);
        Assert.DoesNotContain("private-content", prompt);
    }

    [Fact]
    public void SettingsAreAtomicAndIgnoreUnknownSecretsAndMalformedData()
    {
        var path = Path.Combine(Root, "settings.json");
        var store = new JsonSettingsStore(path);
        Assert.Equal(new AppSettings(), store.Load());
        foreach (var bad in new[] { "{", "null", """{"AiMode":"unknown"}""", """{"OllamaModel":null}""" })
        {
            File.WriteAllText(path, bad);
            Assert.Equal(new AppSettings(), store.Load());
        }
        File.WriteAllText(path, """{"ApiKey":"sample"}""");
        var settings = store.Load() with { AiMode = AiConnectionMode.Ollama, OllamaModel = "demo", CustomRulesFilePath = "demo.json.gz" };
        store.Save(settings);
        Assert.Equal(settings, store.Load());
        Assert.DoesNotContain("ApiKey", File.ReadAllText(path), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sample", File.ReadAllText(path));
        Assert.Empty(Directory.GetFiles(Root, "*.tmp"));
    }
}
