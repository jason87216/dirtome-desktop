using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using DirTome.Core.Storage;

[assembly: InternalsVisibleTo("DirTome.Core.Tests")]

namespace DirTome.Core.Win32;

public sealed class Win32RecycleBinExecutor : IRecycleBinExecutor
{
    private const uint FOF_ALLOWUNDO = 0x0040, FOF_NOERRORUI = 0x0400, FOF_WANTNUKEWARNING = 0x4000;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000, FOFX_EARLYFAILURE = 0x00100000;
    private const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x0080;
    private const int E_ABORT = unchecked((int)0x80004004);
    private readonly bool _forceCannotRecycle;

    public Win32RecycleBinExecutor() { }

    // The integration test can only remove permission to recycle, never grant it.
    private readonly Action? _beforePreDeleteCheck;
    internal Win32RecycleBinExecutor(bool forceCannotRecycle, Action? beforePreDeleteCheck = null)
    {
        _forceCannotRecycle = forceCannotRecycle;
        _beforePreDeleteCheck = beforePreDeleteCheck;
    }
    internal int? PreDeleteHResult { get; private set; }

    internal static int EvaluatePreDeleteFlags(uint dwFlags, out bool cannotRecycle)
    {
        cannotRecycle = (dwFlags & TSF_DELETE_RECYCLE_IF_POSSIBLE) == 0;
        return cannotRecycle ? E_ABORT : 0;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetDriveTypeW(string root);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint QueryDosDeviceW(string name, StringBuilder buffer, uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetLongPathNameW(string path, StringBuilder buffer, uint length);

    internal static DriveRecycleSupport ClassifyDrive(uint type) =>
        type == 3 /* DRIVE_FIXED */ ? DriveRecycleSupport.Fixed : DriveRecycleSupport.NonRecyclable;

    // SUBST also reports DRIVE_FIXED but maps to a path, potentially inside a protected root.
    internal static DriveRecycleSupport ClassifyDrive(uint type, string device)
    {
        const string prefix = @"\Device\";
        return device.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && device.Length > prefix.Length &&
            device.IndexOf('\\', prefix.Length) < 0 ? ClassifyDrive(type) : DriveRecycleSupport.NonRecyclable;
    }

    public DriveRecycleSupport CheckDriveSupport(string normalizedPath)
    {
        if (!OperatingSystem.IsWindows()) return DriveRecycleSupport.Unavailable;
        if (SafeRecycleGuard.NormalizeTarget(normalizedPath) is not { } path) return DriveRecycleSupport.NonRecyclable;
        var drive = path[..2];
        var type = GetDriveTypeW(drive + @"\");
        if (ClassifyDrive(type) != DriveRecycleSupport.Fixed) return DriveRecycleSupport.NonRecyclable;
        var device = new StringBuilder(512);
        return QueryDosDeviceW(drive, device, (uint)device.Capacity) == 0
            ? DriveRecycleSupport.Unavailable : ClassifyDrive(type, device.ToString());
    }

    public RecycleExecutionResult MoveToRecycleBin(string normalizedPath, AtlasItemType itemType,
        FolderIdentity? expectedIdentity = null)
    {
        if (!OperatingSystem.IsWindows()) return Blocked(RecycleBlockReason.Unavailable);
        if (SafeRecycleGuard.IsNetworkShare(normalizedPath)) return Blocked(RecycleBlockReason.NonRecyclableDrive);
        if (SafeRecycleGuard.NormalizeTarget(normalizedPath) is not { } path)
            return Blocked(RecycleBlockReason.InvalidPath);
        if (CheckDriveSupport(path) != DriveRecycleSupport.Fixed)
            return Blocked(RecycleBlockReason.NonRecyclableDrive);

        return ExecuteOnSta(path, itemType, expectedIdentity);
    }

    [SupportedOSPlatform("windows")]
    private RecycleExecutionResult ExecuteOnSta(string path, AtlasItemType itemType, FolderIdentity? expectedIdentity)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return Execute(path, itemType, expectedIdentity);
        RecycleExecutionResult? result = null;
        var thread = new Thread(() => result = Execute(path, itemType, expectedIdentity)) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return result!;
    }

    private static RecycleExecutionResult Blocked(RecycleBlockReason reason) =>
        new(RecycleExecutionStatus.Blocked, null,
            reason == RecycleBlockReason.IdentityMismatch ? "IDENTITY_MISMATCH" : reason.ToString(),
            SafeRecycleGuard.BlockMessage(reason)!);

    private static RecycleExecutionResult Failed(int hr) =>
        new(RecycleExecutionStatus.Failed, null, $"0x{hr:X8}", "無法確認項目已移至資源回收筒，請重新整理後查看。");

    [SupportedOSPlatform("windows")]
    private RecycleExecutionResult Execute(string path, AtlasItemType type, FolderIdentity? expectedIdentity)
    {
        try
        {
            // Resolve independently of caller-supplied roots and snapshots.
            var folders = new KnownFoldersResolver().Resolve();
            var guard = new SafeRecycleGuard(folders, CheckDriveSupport);
            if (guard.IsProtected(path)) return Blocked(RecycleBlockReason.HardProtectedRoot);
            if (new[] { "Windows", "UserProfile", "ProgramFiles", "ProgramFilesX86", "ProgramData",
                        "LocalAppData", "RoamingAppData" }.Any(key => !folders.ContainsKey(key)))
                return Blocked(RecycleBlockReason.Unavailable);

            expectedIdentity ??= Win32FileMetadata.TryGetItemIdentity(path);
            var reason = CheckTarget(path, type, expectedIdentity);
            if (reason != RecycleBlockReason.None) return Blocked(reason);
            var native = path.Replace('/', '\\');
            // Reject DOS short names such as PROGRA~1 before handing the path to Shell.
            var expanded = new StringBuilder(native.Length + 1);
            if (GetLongPathNameW(native, expanded, (uint)expanded.Capacity) != native.Length ||
                !native.Equals(expanded.ToString(), StringComparison.OrdinalIgnoreCase))
                return Blocked(RecycleBlockReason.InvalidPath);
            return Perform(native, new ProgressSink(this, path, type, expectedIdentity));
        }
        catch (Exception ex) { return Failed(ex.HResult); }
    }

    private RecycleBlockReason CheckTarget(string path, AtlasItemType type, FolderIdentity? expectedIdentity)
    {
        if (CheckDriveSupport(path) != DriveRecycleSupport.Fixed) return RecycleBlockReason.NonRecyclableDrive;
        if (expectedIdentity == null || Win32FileMetadata.Read(path) is not
            { IsReparsePoint: false, IsCloudPlaceholder: false } info)
            return RecycleBlockReason.IdentityMismatch;
        if (!Enum.IsDefined(type) || info.IsDirectory != (type == AtlasItemType.Folder))
            return RecycleBlockReason.Unavailable;
        return Win32FileMetadata.TryGetItemIdentity(path) == expectedIdentity
            ? RecycleBlockReason.None : RecycleBlockReason.IdentityMismatch;
    }

    private static RecycleExecutionResult Unconfirmed() =>
        new(RecycleExecutionStatus.RecycleOutcomeUncertain, null, "RECYCLE_ITEM_NOT_CONFIRMED",
            "無法確認回收結果。請先查看資源回收筒和原本的位置，再重新整理清單。");

    [SupportedOSPlatform("windows")]
    private static RecycleExecutionResult Perform(string native, ProgressSink sink)
    {
        var clsid = new Guid("3AD05575-8857-4850-9277-11B85BDB8E09");
        var operation = (IFileOperation)Activator.CreateInstance(Type.GetTypeFromCLSID(clsid, true)!)!;
        IShellItem? item = null;
        try
        {
            operation.SetOperationFlags(FOFX_RECYCLEONDELETE | FOF_ALLOWUNDO | FOF_WANTNUKEWARNING |
                FOF_NOERRORUI | FOFX_EARLYFAILURE);
            SHCreateItemFromParsingName(native, 0, typeof(IShellItem).GUID, out item);
            item.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out var shellPath);
            if (!native.Equals(shellPath, StringComparison.OrdinalIgnoreCase))
                return Blocked(RecycleBlockReason.InvalidPath);
            operation.DeleteItem(item, sink);
            int hr = operation.PerformOperations();
            if (sink.BlockReason != RecycleBlockReason.None) return Blocked(sink.BlockReason);
            if (sink.CannotRecycle)
                return new(RecycleExecutionStatus.CannotRecycleAborted, null, "CannotRecycle",
                    "這個項目無法移至資源回收筒，已停止操作。");
            if (sink.Allowed && (sink.PostResult != 0 || !sink.Recycled)) return Unconfirmed();
            operation.GetAnyOperationsAborted(out var aborted);
            if (sink.Allowed && (aborted || hr < 0)) return Unconfirmed();
            if (sink.PostResult is < 0) hr = sink.PostResult.Value;
            if (hr is E_ABORT or unchecked((int)0x800704C7) or unchecked((int)0x80270000) || (hr >= 0 && aborted))
                return new(RecycleExecutionStatus.UserCancelled, null, "Cancelled", "已取消操作。");
            if (hr < 0) return Failed(hr);
            if (!sink.Allowed)
                return Failed(unchecked((int)0x80004005));
            return new(RecycleExecutionStatus.Succeeded, null, null, "已移至資源回收筒。");
        }
        catch (Exception) when (sink.Allowed) { return Unconfirmed(); }
        finally
        {
            if (item != null) Marshal.ReleaseComObject(item);
            Marshal.ReleaseComObject(operation);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(string path, nint bindContext, in Guid id, out IShellItem item);

    [ComImport, Guid("43826D1E-E718-42EE-BC55-A1E261C37BFE"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler();
        void GetParent();
        void GetDisplayName(uint mode, [MarshalAs(UnmanagedType.LPWStr)] out string name);
    }

    // Unused vtable slots are kept in SDK order. There is no bulk operation in the public API.
    [ComImport, Guid("947AAB5F-0A5C-4C13-B4D6-4BF7836FC9F8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise();
        void Unadvise();
        void SetOperationFlags(uint flags);
        void SetProgressMessage();
        void SetProgressDialog();
        void SetProperties();
        void SetOwnerWindow();
        void ApplyPropertiesToItem();
        void ApplyPropertiesToItems();
        void RenameItem();
        void RenameItems();
        void MoveItem();
        void MoveItems();
        void CopyItem();
        void CopyItems();
        void DeleteItem(IShellItem item, IFileOperationProgressSink sink);
        void DeleteItems();
        void NewItem();
        [PreserveSig] int PerformOperations();
        void GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComVisible(true), Guid("04B0F1A7-9490-44BC-96E1-4296A31252E2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hr);
        [PreserveSig] int PreRenameItem(uint flags, nint item, nint name);
        [PreserveSig] int PostRenameItem(uint flags, nint item, nint name, int hr, nint created);
        [PreserveSig] int PreMoveItem(uint flags, nint item, nint folder, nint name);
        [PreserveSig] int PostMoveItem(uint flags, nint item, nint folder, nint name, int hr, nint created);
        [PreserveSig] int PreCopyItem(uint flags, nint item, nint folder, nint name);
        [PreserveSig] int PostCopyItem(uint flags, nint item, nint folder, nint name, int hr, nint created);
        [PreserveSig] int PreDeleteItem(uint dwFlags, IShellItem psiItem);
        [PreserveSig] int PostDeleteItem(uint flags, nint item, int hr, nint created);
        [PreserveSig] int PreNewItem(uint flags, nint folder, nint name);
        [PreserveSig] int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int hr, nint created);
        [PreserveSig] int UpdateProgress(uint total, uint done);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class ProgressSink(Win32RecycleBinExecutor owner, string path, AtlasItemType type,
        FolderIdentity? expectedIdentity)
        : IFileOperationProgressSink
    {
        public bool CannotRecycle { get; private set; }
        public bool Allowed { get; private set; }
        public RecycleBlockReason BlockReason { get; private set; }
        public int? PostResult { get; private set; }
        public bool Recycled { get; private set; }

        public int PreDeleteItem(uint dwFlags, IShellItem psiItem)
        {
            if (owner._forceCannotRecycle) dwFlags &= ~TSF_DELETE_RECYCLE_IF_POSSIBLE;
            var hr = EvaluatePreDeleteFlags(dwFlags, out var cannotRecycle);
            CannotRecycle |= cannotRecycle;
            if (Allowed) BlockReason = RecycleBlockReason.Unavailable;
            if (BlockReason == RecycleBlockReason.None)
            {
                try
                {
                    owner._beforePreDeleteCheck?.Invoke();
                    psiItem.GetDisplayName(0x80058000 /* SIGDN_FILESYSPATH */, out var shellPath);
                    var actual = SafeRecycleGuard.NormalizeTarget(shellPath);
                    BlockReason = actual != null && actual.Equals(path, StringComparison.OrdinalIgnoreCase)
                        ? owner.CheckTarget(actual, type, expectedIdentity)
                        : RecycleBlockReason.IdentityMismatch;
                }
                catch (Exception) { BlockReason = RecycleBlockReason.IdentityMismatch; }
            }
            if (CannotRecycle || BlockReason != RecycleBlockReason.None) hr = E_ABORT;
            Allowed = hr == 0;
            owner.PreDeleteHResult = hr;
            return hr;
        }

        public int PostDeleteItem(uint flags, nint item, int hr, nint created)
        {
            PostResult = hr;
            Recycled = created != 0;
            return 0;
        }

        public int StartOperations() => 0;
        public int FinishOperations(int hr) => 0;
        public int PreRenameItem(uint flags, nint item, nint name) => E_ABORT;
        public int PostRenameItem(uint flags, nint item, nint name, int hr, nint created) => 0;
        public int PreMoveItem(uint flags, nint item, nint folder, nint name) => E_ABORT;
        public int PostMoveItem(uint flags, nint item, nint folder, nint name, int hr, nint created) => 0;
        public int PreCopyItem(uint flags, nint item, nint folder, nint name) => E_ABORT;
        public int PostCopyItem(uint flags, nint item, nint folder, nint name, int hr, nint created) => 0;
        public int PreNewItem(uint flags, nint folder, nint name) => E_ABORT;
        public int PostNewItem(uint flags, nint folder, nint name, nint template, uint attributes, int hr, nint created) => 0;
        public int UpdateProgress(uint total, uint done) => 0;
        public int ResetTimer() => 0;
        public int PauseTimer() => 0;
        public int ResumeTimer() => 0;
    }
}
