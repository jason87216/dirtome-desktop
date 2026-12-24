using System.Text;
using System.Text.RegularExpressions;
using DirTome.Core.Win32;

namespace DirTome.Core.Ai;

public sealed record FilePreviewReadResult(bool Succeeded, string? PreviewText, int LinesRead,
    bool WasTruncated, string? FailureReason);

public static class SafeFilePreviewReader
{
    private const int ByteLimit = 16 * 1024, CharacterLimit = 4000;
    private const string NotText = "這不是純文字檔，無法讀取開頭內容。";
    private const string SensitiveFile = "這是可能含帳號或金鑰的敏感檔案，已自動略過不讀取內容。";
    private const string SavedKeyFound = "檔案開頭包含已儲存的金鑰，已停止讀取。";
    private const string Unavailable = "無法安全讀取這個檔案，請確認位置和存取權限。";
    private static readonly HashSet<string> SensitiveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".key", ".pem", ".p12", ".pfx", ".jks", ".kdbx", ".crt", ".cer", ".der",
        ".ppk", ".ovpn", ".netrc", ".npmrc", ".pypirc", ".htpasswd"
    };
    private static readonly string[] SensitiveNameTokens =
    [
        "id_rsa", "id_ed25519", "id_ecdsa", "id_dsa", "known_hosts", "authorized_keys",
        "credential", "secret", "password", "passwd", "token", "oauth",
        "apikey", "api_key", "api-key", "private_key", "privatekey",
        "keystore", "wallet", "seedphrase", "recovery_code", "cookies"
    ];
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static bool IsSensitiveFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) return false;
        var name = fileName.Trim();
        if (name.Equals(".env", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)) return true;
        var ext = Path.GetExtension(name);
        if (ext.Length > 0 && SensitiveExtensions.Contains(ext)) return true;
        foreach (var token in SensitiveNameTokens)
            if (name.Contains(token, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
    private static readonly Regex Credentials = new(
        @"sk-[A-Za-z0-9_-]{12,}|gh[po]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|" +
        @"AIza[0-9A-Za-z_-]{20,}|AKIA[0-9A-Z]{16}|(?i:Bearer\s+[A-Za-z0-9._~+/-]+=*|" +
        @"(?:api[_-]?key|secret|token|password|passwd)[""']?\s*[:=]\s*(?:""[^""]*""|'[^']*'|[^\s,'"";]+))",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static FilePreviewReadResult Fail(string reason) => new(false, null, 0, false, reason);

    public static FilePreviewReadResult ReadPreview(string rawPath, int maxLines, Func<string, string> cleaner,
        string? secretToBlock = null, int maxCharacters = CharacterLimit)
    {
        try
        {
            if (WindowsPathHelper.NormalizePath(rawPath) is not { } path || !Path.IsPathFullyQualified(rawPath)
                || path is not [_, ':', '/', ..] || path.AsSpan(2).Contains(':')) return Fail(Unavailable);
            if (IsSensitiveFileName(WindowsPathHelper.DisplayName(path))) return Fail(SensitiveFile);
            if (Win32FileMetadata.Read(path, out var missing) is not { } info)
                return Fail(missing ? "找不到這個檔案。" : Unavailable);
            if (info.IsDirectory) return Fail("只有單一檔案可以預覽開頭內容。");
            if (info.IsCloudPlaceholder) return Fail("這個檔案目前只在雲端，不開檔以免觸發下載。");
            if (info.IsReparsePoint) return Fail("這是連結檔案，基於安全不讀取內容。");

            // Confirm the opened handle still names the same local file before reading any bytes.
            if (Win32FileMetadata.TryGetItemIdentity(path) is not { } id) return Fail(Unavailable);
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (Win32FileMetadata.TryGetHandleIdentity(stream.SafeFileHandle) != id) return Fail(Unavailable);
            var buffer = new byte[ByteLimit];
            var count = stream.ReadAtLeast(buffer, ByteLimit, throwOnEndOfStream: false);
            var truncated = stream.Length > ByteLimit;
            var bytes = buffer.AsSpan(0, count);
            if (bytes.StartsWith(Encoding.UTF8.Preamble)) bytes = bytes[3..];
            var controls = 0;
            foreach (var b in bytes)
            {
                if (b == 0) return Fail(NotText);
                if ((b < 32 && b is not (9 or 10 or 13)) || b == 127) controls++;
            }
            if (controls * 20 > bytes.Length) return Fail(NotText);

            // Only a byte-limited read may leave an incomplete UTF-8 sequence (up to 3 bytes) pending.
            var chars = new char[bytes.Length];
            var length = StrictUtf8.GetDecoder().GetChars(bytes, chars, flush: !truncated);
            using var reader = new StringReader(new string(chars, 0, length));
            var preview = new StringBuilder();
            var lines = 0;
            maxLines = Math.Clamp(maxLines, 1, 50);
            var charCap = Math.Clamp(maxCharacters, 64, CharacterLimit);
            while (lines < maxLines && reader.ReadLine() is { } line)
            {
                var clean = cleaner(line);
                // A short account name can split a credential prefix or token during identity masking.
                if (clean != line && Credentials.IsMatch(line))
                    clean = cleaner(Credentials.Replace(line, "<REDACTED>"));
                clean = Credentials.Replace(clean, "<REDACTED>");
                var remaining = charCap - preview.Length - (lines == 0 ? 0 : 1);
                if (remaining < 0 || remaining == 0 && clean.Length > 0) { truncated = true; break; }
                if (lines++ > 0) preview.Append('\n');
                if (clean.Length <= remaining) preview.Append(clean);
                else
                {
                    // Check before clipping as well, so the cutoff cannot expose a partial key.
                    if (!string.IsNullOrEmpty(secretToBlock))
                    {
                        var start = clean.IndexOf(secretToBlock, StringComparison.Ordinal);
                        if (start >= 0 && start < remaining) return Fail(SavedKeyFound);
                    }
                    if (char.IsHighSurrogate(clean[remaining - 1])) remaining--;
                    preview.Append(clean, 0, remaining);
                    truncated = true;
                    break;
                }
            }
            var text = preview.ToString();
            if (!string.IsNullOrEmpty(secretToBlock) && text.Contains(secretToBlock, StringComparison.Ordinal))
                return Fail(SavedKeyFound);
            return new(true, text, lines, truncated || reader.Peek() >= 0, null);
        }
        catch (DecoderFallbackException) { return Fail(NotText); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return Fail(Unavailable);
        }
    }
}
