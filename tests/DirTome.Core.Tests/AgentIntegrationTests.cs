using DirTome.App.Services;
using DirTome.App.ViewModels;
using DirTome.Core.Ai;
using DirTome.Core.Services;
using DirTome.Core.Settings;
using DirTome.Core.Win32;

namespace DirTome.Core.Tests;

public sealed class AgentIntegrationTests
{
    private static readonly string Root = Path.GetFullPath("AgentFixture");
    private static readonly string App = Path.Combine(Root, "DirTome App");
    private static readonly string Cli = Path.Combine(App, "cli", "dirtome.exe");
    private static readonly string Skill = Path.Combine(App, "skills", "dirtome", "SKILL.md");

    [Fact]
    public void PublishedFilesTakePrecedenceAndProvideBothFolders()
    {
        string[] files = [Cli, Skill, Path.Combine(App, "dirtome.exe"),
            Path.Combine(Root, "DirTome.sln"), Path.Combine(Root, "skills", "dirtome", "SKILL.md")];
        var info = AgentIntegrationLocator.Detect(Path.Combine(App, "."), "", files.Contains);

        Assert.True(info.IsCliDetected);
        Assert.Equal(Cli, info.CliExecutablePath);
        Assert.Equal(Path.GetDirectoryName(Cli), info.CliDirectoryPath);
        Assert.True(info.IsSkillDetected);
        Assert.Equal(Skill, info.SkillFilePath);
        Assert.Equal(Path.GetDirectoryName(Skill), info.SkillDirectoryPath);
        Assert.Contains($"& '{Cli}'", info.AgentSetupPrompt);
        Assert.Contains(Skill, info.AgentSetupPrompt);
    }

    [Fact]
    public void UnsafeFilesAreSkippedEvenWhenPresent()
    {
        var fallback = Path.Combine(App, "dirtome.exe");
        Dictionary<string, FileMetadata> files = new()
        {
            [Cli] = new(0x400), // Reparse point
            [Skill] = new(0x400000), // Recall on data access
            [fallback] = new(0)
        };
        var info = AgentIntegrationLocator.Detect(App, "", path =>
            files.TryGetValue(path, out var file) && !file.IsReparsePoint && !file.IsCloudPlaceholder);

        Assert.Equal(fallback, info.CliExecutablePath);
        Assert.False(info.IsSkillDetected);
        Assert.DoesNotContain(Cli, info.AgentSetupPrompt);
        Assert.DoesNotContain(Skill, info.AgentSetupPrompt);
    }

    [Fact]
    public void MissingFilesLeaveSetupInstructionsAndSafetyRulesAvailable()
    {
        var info = AgentIntegrationLocator.Detect(App, "", _ => false);

        Assert.False(info.IsCliDetected);
        Assert.Null(info.CliExecutablePath);
        Assert.Null(info.CliDirectoryPath);
        Assert.False(info.IsSkillDetected);
        Assert.Null(info.SkillFilePath);
        Assert.Null(info.SkillDirectoryPath);
        Assert.Contains(@"cli\dirtome.exe", info.AgentSetupPrompt);
        Assert.Contains("PATH", info.AgentSetupPrompt);
        Assert.Contains("ai-record", info.AgentSetupPrompt);
        Assert.Contains("note", info.AgentSetupPrompt);
        Assert.DoesNotContain(App, info.AgentSetupPrompt);
    }

    [Theory]
    [InlineData(true, "Release")]
    [InlineData(false, "Debug")]
    public void SolutionAncestorProvidesSkillAndPreferredBuildBeforePath(bool hasRelease, string expected)
    {
        string Build(string config) => Path.Combine(Root, "src", "DirTome.Cli", "bin", config, "net8.0", "dirtome.exe");
        var skill = Path.Combine(Root, "skills", "dirtome", "SKILL.md");
        var tools = Path.Combine(Root, "tools");
        HashSet<string> files = [Path.Combine(Root, "DirTome.sln"), skill, Build("Debug"), Path.Combine(tools, "dirtome.exe")];
        if (hasRelease) files.Add(Build("Release"));

        var info = AgentIntegrationLocator.Detect(Path.Combine(App, "bin", "Debug"), tools, files.Contains);

        Assert.Equal(Build(expected), info.CliExecutablePath);
        Assert.Equal(skill, info.SkillFilePath);
    }

    [Fact]
    public void PathIgnoresInvalidRelativeAndNetworkEntriesAndUsesFirstSafeExecutable()
    {
        var tools = Path.Combine(Root, "Command Line");
        var path = string.Join(Path.PathSeparator, "", "relative", @"\\server\share", "bad\0path",
            $"\"{tools}\"", Path.Combine(Root, "other"));
        var info = AgentIntegrationLocator.Detect(App, path, file =>
            Path.GetFileName(file) == "dirtome.exe" && file != Cli && file != Path.Combine(App, "dirtome.exe"));

        Assert.Equal(Path.Combine(tools, "dirtome.exe"), info.CliExecutablePath);
        Assert.Equal(tools, info.CliDirectoryPath);
        Assert.False(info.IsSkillDetected);
    }

    [Fact]
    public void DllFallbackUsesDotnetAndQuotesPowerShellPaths()
    {
        var app = Path.Combine(Root, "User's App");
        var dll = Path.Combine(app, "cli", "dirtome.dll");
        var info = AgentIntegrationLocator.Detect(app, "", file => file == dll);

        Assert.True(info.IsCliDetected);
        Assert.Equal(dll, info.CliExecutablePath);
        Assert.Contains($"dotnet '{dll.Replace("'", "''")}'", info.AgentSetupPrompt);
    }

    [Fact]
    public void PowerShellTreatsCurlyApostrophesAsQuotes()
    {
        var prompt = AgentIntegrationLocator.BuildSetupPrompt(@"D:\User’s Tools\dirtome.exe", null);
        Assert.Contains(@"& 'D:\User’’s Tools\dirtome.exe'", prompt);
    }

    [Fact]
    public void MixedSeparatorNetworkPathIsNeverProbed()
    {
        var info = AgentIntegrationLocator.Detect(App, @"\/server\tools", file =>
        {
            Assert.False(file.StartsWith(@"\\", StringComparison.Ordinal));
            return false;
        });
        Assert.False(info.IsCliDetected);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void CommandsRespectEachDetectionAndLeaveSettingsUntouched(bool hasCli, bool hasSkill)
    {
        var info = AgentIntegrationLocator.Detect(App, "", file => hasCli && file == Cli || hasSkill && file == Skill);
        var shell = new Shell();
        var vm = CreateSettings(shell, info);

        Assert.Equal(hasCli, vm.IsCliDetected);
        Assert.Equal(info.CliExecutablePath, vm.CliExecutablePath);
        Assert.Equal(info.CliDirectoryPath, vm.CliDirectoryPath);
        Assert.Equal(hasSkill, vm.IsSkillDetected);
        Assert.Equal(info.SkillFilePath, vm.SkillFilePath);
        Assert.Equal(info.SkillDirectoryPath, vm.SkillDirectoryPath);
        Assert.Equal(info.AgentSetupPrompt, vm.AgentSetupPrompt);

        Assert.True(vm.CopyAgentPromptCommand.CanExecute(null));
        vm.CopyAgentPromptCommand.Execute(null);
        Assert.Equal(info.AgentSetupPrompt, shell.Copied);
        Assert.False(string.IsNullOrWhiteSpace(vm.StatusMessage));
        Assert.Equal(hasCli, vm.OpenCliFolderCommand.CanExecute(null));
        Assert.Equal(hasSkill, vm.OpenSkillFolderCommand.CanExecute(null));
        vm.OpenCliFolderCommand.Execute(null);
        vm.OpenSkillFolderCommand.Execute(null);
        var expected = new[] { info.CliDirectoryPath, info.SkillDirectoryPath }.OfType<string>();
        Assert.Equal(expected, shell.Opened);
        Assert.False(vm.HasUnsavedChanges);
        Assert.False(vm.SaveCommand.CanExecute(null));
    }

    [Fact]
    public void ShellFailuresAreReportedWithoutLeakingErrorsOrClearingEdits()
    {
        var info = AgentIntegrationLocator.Detect(App, "", file => file == Cli || file == Skill);
        var vm = CreateSettings(new Shell { Fail = true }, info);
        foreach (var command in new[] { vm.CopyAgentPromptCommand, vm.OpenCliFolderCommand, vm.OpenSkillFolderCommand })
        {
            vm.OpenAiModel += "x";
            Assert.Null(vm.StatusMessage);
            command.Execute(null);
            Assert.False(string.IsNullOrWhiteSpace(vm.StatusMessage));
            Assert.DoesNotContain("private-error", vm.StatusMessage);
            Assert.True(vm.HasUnsavedChanges);
        }
    }

    private static SettingsViewModel CreateSettings(Shell shell, AgentIntegrationInfo info) =>
        new(new AppSettings(), new JsonSettingsStore(Path.Combine(Root, "settings.json")), new InMemorySecretStore(),
            new HttpAiExplanationClient(), shell, new([], null, null, false, null), Root, Path.Combine(Root, "test.db"),
            (_, _) => { }, agentIntegration: info);

    private sealed class Shell : IPlatformShellService
    {
        public bool Fail { get; init; }
        public string? Copied { get; private set; }
        public List<string> Opened { get; } = [];
        public void CopyText(string text) => Copied = Fail ? throw new IOException("private-error") : text;
        public void OpenFolder(string path) => Opened.Add(Fail ? throw new IOException("private-error") : path);
        public string? PickFolder() => throw new NotSupportedException();
        public string? PickFile() => throw new NotSupportedException();
        public void OpenInExplorer(string path, bool selectFile = false) => throw new NotSupportedException();
        public void OpenSource(string url) => throw new NotSupportedException();
    }
}
