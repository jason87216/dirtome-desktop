using System.ComponentModel;
using System.Runtime.InteropServices;

namespace FolderAtlas.Core.Settings;

public interface ISecretStore
{
    const string OpenAiApiKey = "FolderAtlas:OpenAiApiKey";
    string? GetSecret(string key);
    void SetSecret(string key, string secret);
    void DeleteSecret(string key);
    bool HasSecret(string key);
}

public sealed class InMemorySecretStore : ISecretStore
{
    private readonly Dictionary<string, string> _values = [];
    public string? GetSecret(string key) => _values.GetValueOrDefault(key);
    public void SetSecret(string key, string secret) => _values[key] = secret;
    public void DeleteSecret(string key) => _values.Remove(key);
    public bool HasSecret(string key) => _values.ContainsKey(key);
}

public sealed class WindowsCredentialStore : ISecretStore
{
    private const uint Generic = 1, LocalMachine = 2;
    private const int NotFound = 1168;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Credential
    {
        public uint Flags, Type;
        public string TargetName;
        public nint Comment;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWritten;
        public int CredentialBlobSize;
        public nint CredentialBlob;
        public uint Persist, AttributeCount;
        public nint Attributes, TargetAlias;
        public string UserName;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredReadW(string target, uint type, uint flags, out nint credential);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredWriteW(in Credential credential, uint flags);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool CredDeleteW(string target, uint type, uint flags);

    [DllImport("advapi32.dll")]
    private static extern void CredFree(nint credential);

    private static nint Read(string key)
    {
        if (CredReadW(key, Generic, 0, out var pointer)) return pointer;
        var error = Marshal.GetLastWin32Error();
        if (error == NotFound) return 0;
        throw new Win32Exception(error);
    }

    public string? GetSecret(string key)
    {
        var pointer = Read(key);
        if (pointer == 0) return null;
        try
        {
            var credential = Marshal.PtrToStructure<Credential>(pointer);
            return Marshal.PtrToStringUni(credential.CredentialBlob, credential.CredentialBlobSize / 2);
        }
        finally { CredFree(pointer); }
    }

    public bool HasSecret(string key)
    {
        var pointer = Read(key);
        if (pointer == 0) return false;
        CredFree(pointer);
        return true;
    }

    public void SetSecret(string key, string secret)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        if (secret.Contains('\0')) throw new ArgumentException("金鑰格式不正確。");
        var credential = new Credential
        {
            Type = Generic, TargetName = key, Persist = LocalMachine, UserName = "FolderAtlas",
            CredentialBlobSize = checked(secret.Length * 2), CredentialBlob = Marshal.StringToCoTaskMemUni(secret)
        };
        try
        {
            if (!CredWriteW(in credential, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        finally { Marshal.ZeroFreeCoTaskMemUnicode(credential.CredentialBlob); }
    }

    public void DeleteSecret(string key)
    {
        if (CredDeleteW(key, Generic, 0)) return;
        var error = Marshal.GetLastWin32Error();
        if (error != NotFound) throw new Win32Exception(error);
    }
}
