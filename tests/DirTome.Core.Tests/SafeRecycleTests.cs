using System.Diagnostics;
using DirTome.Core.Rules;
using DirTome.Core.Services;
using DirTome.Core.Storage;
using DirTome.Core.Win32;
using Microsoft.Data.Sqlite;

namespace DirTome.Core.Tests;

public class SafeRecycleTests : RepositoryTest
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
    public async Task UpgradeV2PreservesNotesAndAiAndCommitsIndependentHistory()
    {
        const string path = "D:/memo.txt";
        var note = await Notes.UpsertNoteAsync(path, AtlasItemType.File, "我的備註", ["工作"]);
        var ai = await Notes.SaveAiRecordAsync(path, AtlasItemType.File, AiSourceMode.ManualPaste, "", "", "", "用途");
        Scalar("DROP TABLE IF EXISTS operation_logs; PRAGMA user_version=2;");
        var upgraded = new SqliteNoteRepository(Database);
        Assert.Equal(5L, Scalar("PRAGMA user_version"));
        Assert.Equal(note!.NoteText, (await upgraded.GetNoteByPathAsync(path))?.NoteText);
        Assert.Equal(ai, await upgraded.GetAiRecordByPathAsync(path));

        IOperationLogRepository logs = upgraded;
        var id = await logs.LogOperationStartedAsync("recycle", @"d:\memo.txt", AtlasItemType.File, SafetyLight.Red, true);
        var started = Assert.Single(await logs.GetRecentOperationLogsAsync());
        Assert.Equal(new OperationLogEntry(id, "recycle", path, AtlasItemType.File, SafetyLight.Red, true,
            OperationLogStatus.Started, null, null, started.CreatedAt, null), started);
        await logs.CompleteOperationLogAsync(id, OperationLogStatus.Aborted, "CannotRecycle", "test");
        var next = await logs.LogOperationStartedAsync("recycle", "D:/other", AtlasItemType.Folder, SafetyLight.White, false);
        Assert.Equal(next, Assert.Single(await logs.GetRecentOperationLogsAsync(1)).Id);
        var entries = await new SqliteNoteRepository(Database).GetRecentOperationLogsAsync();
        Assert.Equal(2, entries.Count);
        Assert.NotNull(entries[1].CompletedAt);
        Assert.Equal(started with { Status = OperationLogStatus.Aborted, ErrorCode = "CannotRecycle",
            Message = "test", CompletedAt = entries[1].CompletedAt }, entries[1]);
        Assert.Equal(1L, Scalar("SELECT count(*) FROM items"));
        Scalar("PRAGMA user_version=6");
        Assert.Throws<InvalidDataException>(() => new SqliteNoteRepository(Database));
    }

    private static readonly Dictionary<string, string> Folders = new()
    {
        ["Windows"] = "C:/Windows", ["UserProfile"] = "C:/Users/demo", ["ProgramFiles"] = "C:/Program Files",
        ["ProgramFilesX86"] = "C:/Program Files (x86)", ["ProgramData"] = "C:/ProgramData",
        ["LocalAppData"] = "C:/Users/demo/AppData/Local", ["RoamingAppData"] = "C:/Users/demo/AppData/Roaming"
    };

    private static AtlasItemSnapshot Item(string path, uint attributes = 0x10) =>
        new(path, WindowsPathHelper.DisplayName(path), (attributes & 0x10) == 0 ? AtlasItemType.File : AtlasItemType.Folder,
            BrowseZone.PersonalClutter, new(attributes), new(path, SafetyLight.White, "NO_RULE"), null, null, false);

    private static SafeRecycleGuard Guard() => new(Folders, _ => DriveRecycleSupport.Fixed, ["D:/sync"]);

    [Fact]
    public void ProtectsDriveAndKnownRootsAndTheirAncestorsWithoutProbingDrive()
    {
        var guard = new SafeRecycleGuard(Folders, _ => throw new InvalidOperationException());
        foreach (var path in Folders.Values.Concat(["C:/", "D:/", "C:/Users", "c:/users/demo/appdata", @"c:\windows\"]))
        {
            var result = guard.Evaluate(Item(path));
            Assert.False(result.CanRecycle);
            Assert.Equal(RecycleBlockReason.HardProtectedRoot, result.BlockReason);
        }
        Assert.True(Guard().Evaluate(Item("C:/Windows/Temp")).CanRecycle);
    }

    [Theory]
    [InlineData("C:relative")]
    [InlineData("C:/./Windows")]
    [InlineData("C:/Windows.")]
    [InlineData("C:/Windows /test")]
    [InlineData("C:/safe/../Windows")]
    [InlineData("C:/file:stream")]
    [InlineData("C:/a*")]
    [InlineData("C:/a\0b")]
    [InlineData(@"\\?\GLOBALROOT\Device")]
    public void RefusesAmbiguousTargets(string path) =>
        Assert.Equal(RecycleBlockReason.InvalidPath, Guard().Evaluate(Item(path)).BlockReason);

    [Fact]
    public async Task ProtectsDefaultAndActualDataTreesBeforeExecution()
    {
        var executor = new Executor(() => throw new InvalidOperationException());
        var service = new SafeRecycleService(Notes, Folders, executor);
        foreach (var root in new[] { Folders["LocalAppData"] + "/DirTome",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "DirTome"),
            Notes.DataDirectory })
        {
            foreach (var target in new[] { Item(root), Item(root + "/rules/v1.json", 0),
                Item(root + "/settings.json", 0), Item(root + "/notes.db", 0) })
            {
                Assert.Equal(RecycleBlockReason.HardProtectedRoot, service.Evaluate(target).BlockReason);
                Assert.Equal(nameof(RecycleBlockReason.HardProtectedRoot), (await service.MoveToRecycleBinAsync(target)).ErrorCode);
            }
            Assert.True(service.Evaluate(Item(root + "-backup")).CanRecycle);
        }
        Assert.Equal(0, executor.Calls);
        Assert.Empty(await Notes.GetRecentOperationLogsAsync());
    }

    [Fact]
    public void BlocksMissingUnknownAndReparsePoints()
    {
        var item = Item("D:/thing");
        Assert.Equal(RecycleBlockReason.Missing, Guard().Evaluate(item with { IsMissing = true }).BlockReason);
        Assert.Equal(RecycleBlockReason.Unavailable, Guard().Evaluate(item with { Metadata = null }).BlockReason);
        Assert.Equal(RecycleBlockReason.ReparsePoint, Guard().Evaluate(Item("D:/link", 0x410)).BlockReason);
    }

    [Fact]
    public void BlocksRealJunction()
    {
        if (!OperatingSystem.IsWindows()) return;
        var target = Directory.CreateDirectory(Path.Combine(Root, "target")).FullName;
        var link = Path.Combine(Root, "junction");
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/d", "/c", "mklink", "/J", link, target])
            { UseShellExecute = false, CreateNoWindow = true })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        try
        {
            var snapshot = Item(link) with { Metadata = Win32FileMetadata.Read(link) };
            Assert.Equal(RecycleBlockReason.ReparsePoint, Guard().Evaluate(snapshot).BlockReason);
        }
        finally { Directory.Delete(link); }
    }

    [Theory]
    [InlineData("C:/Users/demo/OneDrive")]
    [InlineData("C:/Users/demo/OneDrive - Office/Folder")]
    [InlineData("C:/Users/demo/Dropbox/file")]
    [InlineData("C:/Users/demo/Google Drive/file")]
    [InlineData("C:/Users/demo/iCloudDrive/file")]
    [InlineData("C:/Users/demo/iCloud Drive/file")]
    [InlineData("D:/SYNC/test")]
    public void DetectsCloudRootsWithPathBoundaries(string path)
    {
        Assert.True(Guard().Evaluate(Item(path)).IsCloudSynced);
        Assert.False(Guard().Evaluate(Item("D:/sync-old")).IsCloudSynced);
        Assert.False(Guard().Evaluate(Item("C:/Users/demo/Dropbox-old")).IsCloudSynced);
        Assert.True(Guard().Evaluate(Item("D:/placeholder", 0x400000)).IsCloudSynced);
    }

    [Fact]
    public void ConfirmationPreservesPersonalContextAndRuleWarningsRegardlessOfAi()
    {
        const string path = "D:/tool";
        var rule = new Rule("app", "self", new([], [], [], []), false, new("program", "false", "reinstall"),
            new("程式", "", "無法啟動", "", "zh-TW"), [], "", false);
        var item = Item(path) with
        {
            Evaluation = new(path, SafetyLight.Red, "RULE", rule),
            Note = new(5, path, "d:/tool", AtlasItemType.Folder, "tool", "筆記\n第二行 ", ["甲", "乙"],
                DateTimeOffset.UtcNow, null, null)
        };
        var result = Guard().Evaluate(item);
        Assert.True(result.CanRecycle && result.IsRedWarning && result.IsProgramBody && result.HasUserNote);
        Assert.Equal(rule.Text.Name, result.RuleName);
        Assert.Equal(rule.Text.IfDeleted, result.IfDeleted);
        Assert.Equal(item.Note.NoteText, result.UserNoteText);
        Assert.Equal(item.Note.Tags, result.UserTags);
        var ai = new AiRecord(5, "d:/tool", AiSourceMode.Ollama, "", "", "", "safe, green", DateTimeOffset.UtcNow);
        Assert.Equal(result, Guard().Evaluate(item with { AiRecord = ai }));
        Assert.True(Guard().Evaluate(Item("C:/Program Files/tool")).IsProgramBody);
        Assert.True(Guard().Evaluate(Item("C:/Program Files (x86)/tool")).IsProgramBody);
        Assert.False(Guard().Evaluate(Item("C:/Program Files-other/tool")).IsProgramBody);
    }

    private sealed class Executor(Func<RecycleExecutionResult> execute) : IRecycleBinExecutor
    {
        public DriveRecycleSupport Support { get; init; } = DriveRecycleSupport.Fixed;
        public int Calls { get; private set; }
        public DriveRecycleSupport CheckDriveSupport(string normalizedPath) => Support;
        public RecycleExecutionResult MoveToRecycleBin(string normalizedPath, AtlasItemType itemType, FolderIdentity? expectedIdentity = null)
        {
            Calls++;
            return execute();
        }
    }

    [Theory]
    [InlineData(RecycleExecutionStatus.Succeeded, OperationLogStatus.Succeeded)]
    [InlineData(RecycleExecutionStatus.CannotRecycleAborted, OperationLogStatus.Aborted)]
    [InlineData(RecycleExecutionStatus.UserCancelled, OperationLogStatus.Aborted)]
    [InlineData(RecycleExecutionStatus.Blocked, OperationLogStatus.Aborted)]
    [InlineData(RecycleExecutionStatus.Failed, OperationLogStatus.Failed)]
    public async Task ExecutionSeesCommittedStartAndFinishesSameRow(RecycleExecutionStatus expected, OperationLogStatus status)
    {
        var path = Path.Combine(Root, "test.txt");
        File.WriteAllText(path, "keep");
        var snapshot = Item(path, 0) with { Note = await Notes.UpsertNoteAsync(path, AtlasItemType.File, "private", []) };
        object? observed = null;
        var executor = new Executor(() =>
        {
            observed = Scalar("SELECT status FROM operation_logs");
            if (expected == RecycleExecutionStatus.Failed) throw new IOException("private");
            return new(expected, null, expected == RecycleExecutionStatus.Succeeded ? null : "test", "result");
        });
        var service = new SafeRecycleService(Notes, Folders, executor);
        var result = await service.MoveToRecycleBinAsync(snapshot);
        Assert.Equal("started", observed);
        Assert.Equal(1, executor.Calls);
        Assert.Equal(expected, result.Status);
        var row = Assert.Single(await Notes.GetRecentOperationLogsAsync());
        Assert.Equal(row.Id, result.LogId);
        Assert.Equal(status, row.Status);
        Assert.True(row.HadUserNote);
        Assert.NotNull(row.CompletedAt);
        Assert.Equal(result.ErrorCode, row.ErrorCode);
        Assert.Equal(result.Message, row.Message);
        Assert.DoesNotContain("private", row.Message);
        Assert.Equal("keep", File.ReadAllText(path));
    }

    [Fact]
    public async Task RechecksDriveAndDoesNotExecuteWithoutCommittedLog()
    {
        var snapshot = Item("D:/test");
        var executor = new Executor(() => throw new InvalidOperationException());
        var service = new SafeRecycleService(Notes, Folders, executor);
        Assert.True(service.Evaluate(snapshot).CanRecycle);
        Assert.Equal(RecycleExecutionStatus.Blocked, (await service.MoveToRecycleBinAsync(Item("C:/Windows"))).Status);
        Assert.Equal(RecycleExecutionStatus.UserCancelled,
            (await service.MoveToRecycleBinAsync(snapshot, new CancellationToken(true))).Status);
        Assert.Empty(await Notes.GetRecentOperationLogsAsync());
        Scalar("DROP TABLE operation_logs");
        Assert.Equal(RecycleExecutionStatus.Failed, (await service.MoveToRecycleBinAsync(snapshot)).Status);
        Assert.Equal(0, executor.Calls);
    }

    [Theory]
    [InlineData(2u)]
    [InlineData(4u)]
    [InlineData(5u)]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(6u)]
    public async Task OnlyFixedDrivesMayExecute(uint driveType)
    {
        Assert.Equal(DriveRecycleSupport.Fixed, Win32RecycleBinExecutor.ClassifyDrive(3));
        var executor = new Executor(() => throw new InvalidOperationException())
            { Support = Win32RecycleBinExecutor.ClassifyDrive(driveType) };
        var service = new SafeRecycleService(Notes, Folders, executor);
        var item = Item("Z:/sample");
        Assert.Equal(RecycleBlockReason.NonRecyclableDrive, service.Evaluate(item).BlockReason);
        Assert.Equal(RecycleExecutionStatus.Blocked, (await service.MoveToRecycleBinAsync(item)).Status);
        Assert.Equal(0, executor.Calls);
        Assert.Empty(await Notes.GetRecentOperationLogsAsync());
    }

    [Theory]
    [InlineData(0u, true)]
    [InlineData(0x7fu, true)]
    [InlineData(0xffffff7fu, true)]
    [InlineData(0x80u, false)]
    [InlineData(uint.MaxValue, false)]
    public void PreDeleteRequiresRecycleFlag(uint flags, bool expectedAbort)
    {
        var hr = Win32RecycleBinExecutor.EvaluatePreDeleteFlags(flags, out var cannotRecycle);
        Assert.Equal(expectedAbort, cannotRecycle);
        Assert.Equal(expectedAbort ? unchecked((int)0x80004004) : 0, hr);
    }

    [Fact]
    public void NativeExecutorRejectsNetworkAndAbsentDrive()
    {
        if (!OperatingSystem.IsWindows()) return;
        var executor = new Win32RecycleBinExecutor(forceCannotRecycle: true);
        var unused = Enumerable.Range('D', 'Z' - 'D' + 1).Select(c => $"{(char)c}:\\")
            .Except(Environment.GetLogicalDrives(), StringComparer.OrdinalIgnoreCase).First();
        foreach (var path in new[] { @"\\server\share\item", unused + "item" })
        {
            Assert.Equal(DriveRecycleSupport.NonRecyclable, executor.CheckDriveSupport(path));
            Assert.Equal(RecycleExecutionStatus.Blocked, executor.MoveToRecycleBin(path, AtlasItemType.File).Status);
        }
    }

    [Fact]
    public async Task ServiceRejectsChangedIdentityEvenWithCustomExecutor()
    {
        var file = Path.Combine(Root, "file.txt");
        File.WriteAllText(file, "keep");
        var executor = new Executor(() => new(RecycleExecutionStatus.Succeeded, null, null, ""));
        var service = new SafeRecycleService(Notes, Folders, executor);
        var snapshot = Item(file, 0);
        var check = service.Evaluate(snapshot);
        var identity = Assert.IsType<FolderIdentity>(check.TargetIdentity);
        Assert.Null(Win32FileMetadata.TryGetFolderIdentity(file));
        Assert.Equal(Win32FileMetadata.TryGetFolderIdentity(Root), Win32FileMetadata.TryGetItemIdentity(Root));
        foreach (var different in new[] { identity with { VolumeSerial = identity.VolumeSerial ^ 1 },
            identity with { FileId = identity.FileId ^ 1 } })
        {
            var result = await service.MoveToRecycleBinAsync(snapshot, check with { TargetIdentity = different });
            Assert.Equal("IDENTITY_MISMATCH", result.ErrorCode);
            var native = new Win32RecycleBinExecutor(forceCannotRecycle: true);
            Assert.Equal("IDENTITY_MISMATCH", native.MoveToRecycleBin(file, AtlasItemType.File, different).ErrorCode);
            Assert.Null(native.PreDeleteHResult);
        }
        Assert.Equal(0, executor.Calls);
        Assert.Equal("keep", File.ReadAllText(file));
    }

    [Fact]
    public async Task RealShellRechecksIdentityInsidePreDeleteBeforeAllowingRemoval()
    {
        var path = Path.Combine(Root, "original.txt");
        File.WriteAllText(path, "keep");
        var executor = new Win32RecycleBinExecutor(forceCannotRecycle: true, beforePreDeleteCheck: () =>
        {
            File.Move(path, Path.Combine(Root, "moved.txt"));
            File.WriteAllText(path, "replacement");
        });
        var service = new SafeRecycleService(Notes, new KnownFoldersResolver().Resolve(), executor);
        var snapshot = Item(path, 0);
        var result = await service.MoveToRecycleBinAsync(snapshot, service.Evaluate(snapshot));
        Assert.Equal(unchecked((int)0x80004004), executor.PreDeleteHResult);
        Assert.Equal("replacement", File.ReadAllText(path));
        Assert.Equal("IDENTITY_MISMATCH", result.ErrorCode);
        Assert.Equal(OperationLogStatus.Aborted, Assert.Single(await Notes.GetRecentOperationLogsAsync()).Status);
    }

    [Fact]
    public async Task RealShellPreDeleteAbortLeavesOriginalFileIntact()
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Root, "回收測試.txt");
        File.WriteAllText(path, "must survive");
        var executor = new Win32RecycleBinExecutor(forceCannotRecycle: true);
        var service = new SafeRecycleService(Notes, new KnownFoldersResolver().Resolve(), executor);
        var result = await service.MoveToRecycleBinAsync(Item(path, 0));
        Assert.Equal("must survive", File.ReadAllText(path));
        Assert.Equal(unchecked((int)0x80004004), executor.PreDeleteHResult);
        Assert.Equal(RecycleExecutionStatus.CannotRecycleAborted, result.Status);
        Assert.Equal(OperationLogStatus.Aborted, Assert.Single(await Notes.GetRecentOperationLogsAsync()).Status);
    }

    [Fact]
    public void NetworkSharesAndCloudOnlyItemsFailClosedBeforeDriveProbe()
    {
        var guard = new SafeRecycleGuard(Folders, _ => throw new InvalidOperationException());
        Assert.Equal(RecycleBlockReason.NonRecyclableDrive, guard.Evaluate(Item(@"\\server\share\file")).BlockReason);
        var cloud = guard.Evaluate(Item("C:/cloud", 0x400000));
        Assert.True(cloud.IsCloudSynced);
        Assert.False(cloud.CanRecycle);
        Assert.Equal(RecycleBlockReason.Unavailable, cloud.BlockReason);
    }

    [Fact]
    public void NativeExecutorRevalidatesTypeAndHardRootsIndependentOfSnapshot()
    {
        if (!OperatingSystem.IsWindows()) return;
        var executor = new Win32RecycleBinExecutor(forceCannotRecycle: true);
        var folders = new KnownFoldersResolver().Resolve();
        var protectedResult = executor.MoveToRecycleBin(folders["Windows"], AtlasItemType.Folder);
        Assert.Equal(RecycleExecutionStatus.Blocked, protectedResult.Status);
        Assert.Equal(nameof(RecycleBlockReason.HardProtectedRoot), protectedResult.ErrorCode);
        Assert.Equal(RecycleExecutionStatus.Blocked, executor.MoveToRecycleBin(Root, AtlasItemType.File).Status);
        Assert.Null(executor.PreDeleteHResult);
    }

    [Fact]
    public async Task FailedCompletionPreservesActualOutcomeAndDoesNotRepeatExecution()
    {
        var executor = new Executor(() =>
        {
            Scalar("CREATE TRIGGER reject_update BEFORE UPDATE ON operation_logs BEGIN SELECT RAISE(ABORT,'test'); END;");
            return new(RecycleExecutionStatus.Succeeded, null, null, "test");
        });
        var result = await new SafeRecycleService(Notes, Folders, executor).MoveToRecycleBinAsync(Item("D:/thing"));
        Assert.Equal(RecycleExecutionStatus.Succeeded, result.Status);
        Assert.Equal("LogCompletionFailed", result.ErrorCode);
        Assert.Equal(1, executor.Calls);
        Assert.Equal(OperationLogStatus.Started, Assert.Single(await Notes.GetRecentOperationLogsAsync()).Status);
    }

    [Theory]
    [InlineData(@"\??\C:\Users")]
    [InlineData(@"\??\C:\")]
    [InlineData(@"\Device\Mup\host\share")]
    [InlineData("")]
    public void RefusesSubstitutedDrivesThatCouldAliasProtectedRoots(string device)
    {
        Assert.Equal(DriveRecycleSupport.NonRecyclable, Win32RecycleBinExecutor.ClassifyDrive(3, device));
        Assert.Equal(DriveRecycleSupport.Fixed, Win32RecycleBinExecutor.ClassifyDrive(3, @"\Device\HarddiskVolume7"));
    }
}
