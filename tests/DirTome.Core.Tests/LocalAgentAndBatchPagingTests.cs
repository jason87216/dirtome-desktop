using DirTome.App.Services;
using DirTome.App.ViewModels;
using DirTome.Core.Ai;
using DirTome.Core.Settings;
using DirTome.Core.Storage;

namespace DirTome.Core.Tests;

public sealed class LocalAgentAndBatchPagingTests : RepositoryTest
{
    private sealed class StubShell : IPlatformShellService
    {
        public string? Copied;
        public string? PickFolder() => null;
        public string? PickFile() => null;
        public void CopyText(string text) => Copied = text;
        public void OpenInExplorer(string path, bool selectFile = false) { }
        public void OpenSource(string url) { }
    }

    private sealed class StubClient : IAiExplanationClient
    {
        public AppSettings? LastSettings;
        public string? LastPrompt;
        public string Reply = """{"items":[{"path":"f1.txt","summary":"檔案一"},{"path":"f2.txt","summary":"檔案二"}]}""";
        public Task<string> AskAsync(AppSettings settings, string? apiKey, string prompt, CancellationToken ct)
        {
            LastSettings = settings;
            LastPrompt = prompt;
            return Task.FromResult(Reply);
        }
        public Task<ConnectionTestResult> TestConnectionAsync(AppSettings settings, string? apiKey, CancellationToken ct) =>
            Task.FromResult(new ConnectionTestResult(true, "ok", []));
    }

    [Fact]
    public async Task LocalAgentClientResolvesAutoClaudeCodexAndTestsConnection()
    {
        var binA = Path.Combine(Root, "binA");
        var binB = Path.Combine(Root, "binB");
        var claudeExe = Path.Combine(binA, "claude.exe");
        var codexCmd = Path.Combine(binB, "codex.cmd");
        var pathEnv = $"{binA}{Path.PathSeparator}{binB}";
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { claudeExe, codexCmd };

        string? capturedPrompt = null;
        LocalAgentExecutable? capturedAgent = null;
        var local = new LocalAgentAiClient(
            getPathEnv: () => pathEnv,
            isSafeFile: p => existing.Contains(p),
            runner: (agent, prompt, _) =>
            {
                capturedAgent = agent;
                capturedPrompt = prompt;
                return Task.FromResult("本機助理回覆");
            });

        Assert.Equal(2, local.DetectAvailable().Count);
        Assert.Equal(LocalAgentKind.Claude, local.Resolve(LocalAgentKind.Auto)?.Kind);
        Assert.Equal(LocalAgentKind.Codex, local.Resolve(LocalAgentKind.Codex)?.Kind);

        var testOk = await local.TestConnectionAsync(LocalAgentKind.Auto);
        Assert.True(testOk.Succeeded);

        var http = new HttpAiExplanationClient(localAgent: local);
        var answer = await http.AskAsync(new() { AiMode = AiConnectionMode.LocalAgent, LocalAgent = LocalAgentKind.Codex },
            null, "請說明", CancellationToken.None);
        Assert.Equal("本機助理回覆", answer);
        Assert.Equal(LocalAgentKind.Codex, capturedAgent?.Kind);
        Assert.Equal("請說明", capturedPrompt);

        var emptyLocal = new LocalAgentAiClient(getPathEnv: () => "", isSafeFile: _ => false);
        var testFail = await emptyLocal.TestConnectionAsync(LocalAgentKind.Auto);
        Assert.False(testFail.Succeeded);
        await Assert.ThrowsAsync<AiExplanationException>(() =>
            emptyLocal.AskAsync(LocalAgentKind.Auto, "hi", CancellationToken.None));
    }

    [Fact]
    public void LocalAgentBuildStartInfoUsesStrictReadOnlyFlagsAndRejectsShellMetaInBatchPath()
    {
        var claudeInfo = LocalAgentAiClient.BuildStartInfo(
            new(LocalAgentKind.Claude, "Claude Code", @"C:\tools\claude.exe"), @"C:\tmp\work", @"C:\tmp\work\reply.txt");
        Assert.Equal(@"C:\tools\claude.exe", claudeInfo.FileName);
        Assert.Contains("--print", claudeInfo.ArgumentList);
        Assert.Contains("--tools", claudeInfo.ArgumentList);
        Assert.Contains("", claudeInfo.ArgumentList);
        Assert.Contains("--disable-slash-commands", claudeInfo.ArgumentList);
        Assert.Contains("--no-session-persistence", claudeInfo.ArgumentList);

        var codexInfo = LocalAgentAiClient.BuildStartInfo(
            new(LocalAgentKind.Codex, "Codex", @"C:\tools\codex.exe"), @"C:\tmp\work", @"C:\tmp\work\reply.txt");
        Assert.Equal(@"C:\tools\codex.exe", codexInfo.FileName);
        Assert.Contains("read-only", codexInfo.ArgumentList);
        Assert.Contains("--ephemeral", codexInfo.ArgumentList);
        Assert.Contains("--skip-git-repo-check", codexInfo.ArgumentList);

        Assert.Throws<AiExplanationException>(() => LocalAgentAiClient.BuildStartInfo(
            new(LocalAgentKind.Claude, "Claude Code", @"C:\bad&path\claude.cmd"), @"C:\tmp\work", @"C:\tmp\work\reply.txt"));
    }

    [Fact]
    public async Task BatchAiAutoSplitsLargeFoldersAcrossBatchesAndIncludesNormalSubfolders()
    {
        var tree = Path.Combine(Root, "my-folder");
        var distDir = Path.Combine(tree, "dist");
        Directory.CreateDirectory(distDir);
        File.WriteAllText(Path.Combine(tree, "f1.txt"), "1");
        File.WriteAllText(Path.Combine(tree, "f2.txt"), "2");
        File.WriteAllText(Path.Combine(tree, "f3.txt"), "3");
        File.WriteAllText(Path.Combine(distDir, "report.txt"), "4");

        var shell = new StubShell();
        var client = new StubClient();
        var commits = 0;
        var vm = new BatchAiViewModel(tree, new Dictionary<string, string>(), Notes, client,
            new InMemorySecretStore(), shell, new() { AiMode = AiConnectionMode.LocalAgent, LocalAgent = LocalAgentKind.Claude, AiExplanationLevel = AiExplanationLevel.IncludeFileNames },
            () => commits++, batchSize: 2);

        Assert.True(vm.IsDirectAiMode);
        await vm.ExportStructureCommand.ExecuteAsync();

        // 包含選定根資料夾本身（.）＋ dist ＋ f1 + f2 + f3 + dist/report.txt 共 6 項，每批 2 項分成 3 批
        Assert.Equal(6, vm.ExportedItemCount);
        Assert.Equal(3, vm.TotalBatches);
        Assert.True(vm.IsMultiBatch);
        Assert.True(vm.HasLargeFolderWarning);
        Assert.NotNull(vm.LargeFolderNoticeText);
        Assert.Equal(1, vm.CurrentBatchNumber);
        Assert.Contains("第 1 / 3 批", vm.ExportedPrompt);
        Assert.Contains("[資料夾] .", vm.ExportedPrompt);
        Assert.False(vm.PreviousBatchCommand.CanExecute(null));
        Assert.True(vm.NextBatchCommand.CanExecute(null));

        vm.NextBatchCommand.Execute(null);
        Assert.Equal(2, vm.CurrentBatchNumber);
        Assert.Contains("第 2 / 3 批", vm.ExportedPrompt);
        Assert.True(vm.PreviousBatchCommand.CanExecute(null));

        vm.PreviousBatchCommand.Execute(null);
        Assert.Equal(1, vm.CurrentBatchNumber);

        // 直連本機助理並匯入，應存為 AiSourceMode.LocalAgent 且不寫入個人備註
        await vm.AskAiDirectBatchCommand.ExecuteAsync();
        Assert.Equal(AiConnectionMode.LocalAgent, client.LastSettings?.AiMode);
        Assert.True(vm.HasPreview);
        await vm.CommitImportCommand.ExecuteAsync();
        Assert.Equal(1, commits);

        var rec = await Notes.GetAiRecordByPathAsync(Path.Combine(tree, "f1.txt"));
        Assert.NotNull(rec);
        Assert.Equal(AiSourceMode.LocalAgent, rec.SourceMode);
        Assert.Equal("Claude Code", rec.ModelName);
        Assert.Empty(await Notes.GetAllNotedItemsAsync());
    }

    [Fact]
    public void SettingsRoundTripsLocalAgentModeAndKind()
    {
        var path = Path.Combine(Root, "settings.json");
        var store = new JsonSettingsStore(path);
        var saved = new AppSettings { AiMode = AiConnectionMode.LocalAgent, LocalAgent = LocalAgentKind.Codex };
        store.Save(saved);
        var loaded = store.Load();
        Assert.Equal(AiConnectionMode.LocalAgent, loaded.AiMode);
        Assert.Equal(LocalAgentKind.Codex, loaded.LocalAgent);
    }

    [Fact]
    public async Task BatchAiFollowsMainShowHiddenFilesSetting()
    {
        var tree = Path.Combine(Root, "hidden-check");
        Directory.CreateDirectory(tree);
        var visible = Path.Combine(tree, "normal.txt");
        var hidden = Path.Combine(tree, "secret-config.txt");
        File.WriteAllText(visible, "v");
        File.WriteAllText(hidden, "h");
        File.SetAttributes(hidden, FileAttributes.Hidden);

        var vmOff = new BatchAiViewModel(tree, new Dictionary<string, string>(), Notes, new StubClient(),
            new InMemorySecretStore(), new StubShell(), new() { ShowHiddenFiles = false, AiExplanationLevel = AiExplanationLevel.IncludeFileNames }, () => { });
        await vmOff.ExportStructureCommand.ExecuteAsync();
        Assert.False(vmOff.IncludeHidden);
        Assert.Equal(2, vmOff.ExportedItemCount); // 根資料夾本身 + normal.txt
        Assert.DoesNotContain("secret-config.txt", vmOff.ExportedPrompt);

        var vmOn = new BatchAiViewModel(tree, new Dictionary<string, string>(), Notes, new StubClient(),
            new InMemorySecretStore(), new StubShell(), new() { ShowHiddenFiles = true, AiExplanationLevel = AiExplanationLevel.IncludeFileNames }, () => { });
        await vmOn.ExportStructureCommand.ExecuteAsync();
        Assert.True(vmOn.IncludeHidden);
        Assert.Equal(3, vmOn.ExportedItemCount); // 根資料夾本身 + normal.txt + secret-config.txt
        Assert.Contains("secret-config.txt", vmOn.ExportedPrompt);
    }

    [Fact]
    public async Task BatchImportIncludesSelectedRootFolderAndAcceptsTrailingSlashOnFolders()
    {
        var tree = Path.Combine(Root, "aae");
        var sub = Path.Combine(tree, "templates");
        Directory.CreateDirectory(sub);
        var file = Path.Combine(tree, "SKILL.md");
        File.WriteAllText(file, "content");

        var vm = new BatchAiViewModel(tree, new Dictionary<string, string>(), Notes, new StubClient(),
            new InMemorySecretStore(), new StubShell(), new() { AiExplanationLevel = AiExplanationLevel.IncludeFileNames }, () => { });
        await vm.ExportStructureCommand.ExecuteAsync();
        Assert.Equal(3, vm.ExportedItemCount);
        Assert.Contains("[0] [資料夾] .", vm.ExportedPrompt);
        Assert.Contains("[資料夾] templates", vm.ExportedPrompt);
        Assert.Contains("[檔案] SKILL.md", vm.ExportedPrompt);

        // AI 回傳根資料夾（"."）且給子資料夾加上尾斜線（"templates/"）都應正確匹配寫入
        vm.ImportRawText = """
            {
              "items": [
                { "id": 0, "path": ".", "summary": "aae 技能資料夾本身" },
                { "path": "templates/", "summary": "範本資料夾" },
                { "path": "SKILL.md", "summary": "技能定義檔" }
              ]
            }
            """;
        await vm.PreviewImportCommand.ExecuteAsync();
        Assert.Equal(3, vm.ReadyNewCount);
        Assert.Equal(0, vm.UnmatchedCount);
        Assert.Contains(vm.PreviewItems, i => i.DisplayRelativePath == "." && i.TargetItemType == AtlasItemType.Folder);
        Assert.Contains(vm.PreviewItems, i => i.DisplayRelativePath == "templates" && i.TargetItemType == AtlasItemType.Folder);
        Assert.Contains(vm.PreviewItems, i => i.DisplayRelativePath == "SKILL.md" && i.TargetItemType == AtlasItemType.File);

        await vm.CommitImportCommand.ExecuteAsync();
        Assert.Equal("aae 技能資料夾本身", (await Notes.GetAiRecordByPathAsync(tree))?.ResponseText);
        Assert.Equal("範本資料夾", (await Notes.GetAiRecordByPathAsync(sub))?.ResponseText);
        Assert.Equal("技能定義檔", (await Notes.GetAiRecordByPathAsync(file))?.ResponseText);
    }

    [Fact]
    public void AiSummaryLineSkipsMarkdownHeadingsAndStripsFormatting()
    {
        const string markdown = """
            ## 這是什麼

            我只看得到名稱和位置，**無法確定**這個資料夾來源。
            - **資料夾名稱 `archify`**：推測是封存工具。
            """;
        Assert.Equal("我只看得到名稱和位置，無法確定這個資料夾來源。", AtlasEntryViewModel.ExtractSummaryLine(markdown));
        Assert.Equal("只有標題時回退", AtlasEntryViewModel.ExtractSummaryLine("## 只有標題時回退"));
        Assert.Null(AtlasEntryViewModel.ExtractSummaryLine("   \n---\n  "));
    }

    [Fact]
    public void SingleFolderPromptIncludesConciseLimitAndSecondLevelEntries()
    {
        var folder = Path.Combine(Root, "archify");
        var sub = Path.Combine(folder, "scripts");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(folder, "README.md"), "doc");
        File.WriteAllText(Path.Combine(sub, "archive_runner.py"), "code");

        var norm = DirTome.Core.Win32.WindowsPathHelper.NormalizePath(folder)!;
        var snap = new DirTome.Core.Services.AtlasItemSnapshot(norm, "archify", AtlasItemType.Folder,
            DirTome.Core.Services.BrowseZone.PersonalClutter, DirTome.Core.Win32.Win32FileMetadata.Read(norm),
            new(norm, DirTome.Core.Rules.SafetyLight.White, "NO_RULE", null), null, null, false);
        var prompt = new DeidentifiedPromptBuilder(new Dictionary<string, string>()).Build(snap);

        Assert.Contains("120 字", prompt);
        Assert.Contains("第一層項目範例：", prompt);
        Assert.Contains("第二層項目範例：scripts/archive_runner.py", prompt);
    }

    [Fact]
    public async Task LocalAgentSupportsAntigravityGeminiAndManualCustomPath()
    {
        var bin = Path.Combine(Root, "agents");
        var agyExe = Path.Combine(bin, "agy.exe");
        var geminiCmd = Path.Combine(bin, "gemini.cmd");
        var customExe = Path.Combine(Root, "custom", "my-agy-cli.exe");
        var existing = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { agyExe, geminiCmd, customExe };

        LocalAgentExecutable? ran = null;
        var local = new LocalAgentAiClient(
            getPathEnv: () => bin,
            isSafeFile: p => existing.Contains(p),
            runner: (agent, _, _) => { ran = agent; return Task.FromResult("ok"); });

        Assert.Equal(LocalAgentKind.Antigravity, local.Resolve(LocalAgentKind.Auto)?.Kind);
        Assert.Equal(LocalAgentKind.Gemini, local.Resolve(LocalAgentKind.Gemini)?.Kind);
        Assert.Equal(customExe, local.Resolve(LocalAgentKind.Auto, $"\"{customExe}\"")?.ExecutablePath);
        Assert.Equal(LocalAgentKind.Antigravity, local.Resolve(LocalAgentKind.Auto, customExe)?.Kind);

        var testCustom = await local.TestConnectionAsync(LocalAgentKind.Auto, customExe);
        Assert.True(testCustom.Succeeded);

        var agyInfo = LocalAgentAiClient.BuildStartInfo(
            new(LocalAgentKind.Antigravity, "Antigravity (agy)", agyExe), @"C:\tmp\w", @"C:\tmp\w\out.txt");
        Assert.Contains("--print", agyInfo.ArgumentList);
        Assert.Contains("--sandbox", agyInfo.ArgumentList);
        Assert.Contains("plan", agyInfo.ArgumentList);
        Assert.Contains("low", agyInfo.ArgumentList);

        var http = new HttpAiExplanationClient(localAgent: local);
        Assert.Equal("ok", await http.AskAsync(new()
        {
            AiMode = AiConnectionMode.LocalAgent,
            LocalAgent = LocalAgentKind.Auto,
            LocalAgentExecutablePath = customExe
        }, null, "hi", CancellationToken.None));
        Assert.Equal(customExe, ran?.ExecutablePath);
    }

    [Fact]
    public async Task InspectorClearAndCollapseNoteCommandsWorkAndKeepAiRecordIntact()
    {
        const string path = "D:/demo/item.txt";
        var note = await Notes.UpsertNoteAsync(path, AtlasItemType.File, "留著參考", ["工作"]);
        var ai = await Notes.SaveAiRecordAsync(path, AtlasItemType.File, AiSourceMode.LocalAgent, "本機 AI 助理", "Antigravity (agy)", "p", "這是設定檔");
        var snap = new DirTome.Core.Services.AtlasItemSnapshot(path, "item.txt", AtlasItemType.File,
            DirTome.Core.Services.BrowseZone.PersonalClutter, new(0),
            new(path, DirTome.Core.Rules.SafetyLight.White, "FILE_NO_RULE"), null, note, false, ai);

        var inspector = new InspectorViewModel(Notes, () => { }, _ => { }, ex => throw ex);
        inspector.Attach(new(snap));
        Assert.True(inspector.IsNoteExpanded);
        Assert.True(inspector.HasCurrentNote);
        Assert.True(inspector.ClearNoteCommand.CanExecute(null));
        Assert.False(inspector.SaveCommand.CanExecute(null));

        inspector.CollapseNoteCommand.Execute(null);
        Assert.False(inspector.IsNoteExpanded);

        inspector.IsNoteExpanded = true;
        inspector.NoteText = "修改後內容";
        Assert.True(inspector.SaveCommand.CanExecute(null));
        await inspector.SaveCommand.ExecuteAsync();
        Assert.Equal("修改後內容", (await Notes.GetNoteByPathAsync(path))?.NoteText);

        await inspector.ClearNoteCommand.ExecuteAsync();
        Assert.False(inspector.HasCurrentNote);
        Assert.False(inspector.ClearNoteCommand.CanExecute(null));
        Assert.Null(await Notes.GetNoteByPathAsync(path));
        Assert.Equal("這是設定檔", (await Notes.GetAiRecordByPathAsync(path))?.ResponseText);
    }

    [Fact]
    public async Task PurposeChoiceWorksAcrossLevelsAndAiLightSwitchIsRestrictedToLevel3()
    {
        var extracted = AiLightParser.ExtractFromResponse("這是本機快取資料夾。\n燈號：綠", out var parsedLight);
        Assert.Equal("這是本機快取資料夾。", extracted);
        Assert.Equal(DirTome.Core.Rules.SafetyLight.Green, parsedLight);

        const string path = "D:/demo/cache-folder";
        var rule = new DirTome.Core.Rules.Rule("demo.cache", "self", new(["D:/demo/cache-folder"], [], [], []), false,
            new("program", "true", "impossible"), new("重要設定", "規則說明", "刪了會壞", "留著", "zh-TW"), [], "hash", false);
        var saved = await Notes.SaveAiRecordAsync(path, AtlasItemType.Folder, AiSourceMode.LocalAgent,
            "本機 AI 助理", "Antigravity (agy)", "p", "這是快取", DirTome.Core.Rules.SafetyLight.Green);
        var snap = new DirTome.Core.Services.AtlasItemSnapshot(path, "cache-folder", AtlasItemType.Folder,
            DirTome.Core.Services.BrowseZone.PersonalClutter, new(0x10),
            new(path, DirTome.Core.Rules.SafetyLight.Red, "USER_DATA_LOSS", rule), null, null, false, saved);

        // 層級 2：可切換說明文字 2 選 1，但絕不可切換 AI 燈號
        var entryL2 = new AtlasEntryViewModel(snap, allowAiLight: false);
        var inspector = new InspectorViewModel(Notes, () => { }, _ => { }, ex => throw ex,
            settings: new() { AiExplanationLevel = AiExplanationLevel.IncludeFileNames });
        inspector.Attach(entryL2);
        Assert.True(inspector.CanChoosePurposeSource);
        Assert.False(inspector.CanChooseLightSource);
        Assert.Equal(DirTome.Core.Rules.SafetyLight.Red, entryL2.EffectiveSafetyLight);
        Assert.False(entryL2.ShowAiSummaryInList);

        await inspector.SetAiDisplayPreferencesAsync(preferAiPurpose: true, preferAiLight: true);
        Assert.True(entryL2.PreferAiPurpose);
        Assert.True(entryL2.ShowAiSummaryInList);
        Assert.False(entryL2.IsUsingAiLight);
        Assert.Equal(DirTome.Core.Rules.SafetyLight.Red, entryL2.EffectiveSafetyLight);

        // 切換至層級 3：允許 2 選 1 改用 AI 推測燈號，切回層級 2 立刻恢復規則紅燈
        entryL2.SetAllowAiLight(true);
        inspector.UpdateSettings(new() { AiExplanationLevel = AiExplanationLevel.ReadFilePreview });
        Assert.True(inspector.CanChooseLightSource);
        await inspector.SetAiDisplayPreferencesAsync(preferAiPurpose: true, preferAiLight: true);
        Assert.True(entryL2.IsUsingAiLight);
        Assert.Equal(DirTome.Core.Rules.SafetyLight.Green, entryL2.EffectiveSafetyLight);
        Assert.Equal(DirTome.Core.Rules.SafetyLight.Red, entryL2.SafetyLight); // 規則原評估不變

        // 即使切換為 AI 綠燈，安全回收評估仍嚴守規則原評估（紅燈警示不降級）
        var guard = new DirTome.Core.Win32.SafeRecycleGuard(new Dictionary<string, string>(), _ => DirTome.Core.Win32.DriveRecycleSupport.Fixed);
        var preflight = guard.Evaluate(entryL2.Snapshot);
        Assert.Equal(DirTome.Core.Rules.SafetyLight.Red, preflight.SafetyLight);
        Assert.True(preflight.IsRedWarning);

        // 切離層級 3：立刻強制恢復規則庫燈號
        entryL2.SetAllowAiLight(false);
        inspector.UpdateSettings(new() { AiExplanationLevel = AiExplanationLevel.FoldersOnly });
        Assert.False(inspector.CanChooseLightSource);
        Assert.False(entryL2.IsUsingAiLight);
        Assert.Equal(DirTome.Core.Rules.SafetyLight.Red, entryL2.EffectiveSafetyLight);
    }
}
