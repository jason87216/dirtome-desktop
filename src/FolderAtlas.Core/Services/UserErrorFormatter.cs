using System.ComponentModel;
using System.Security;
using System.Text.RegularExpressions;
using FolderAtlas.Core.Ai;
using Microsoft.Data.Sqlite;

namespace FolderAtlas.Core.Services;

/// <summary>將 .NET、Windows 與 SQLite 例外轉為一般使用者看得懂的白話繁體中文，不直接外洩英文底層錯誤。</summary>
public static class UserErrorFormatter
{
    private static readonly Regex AllowedTechnicalTerms = new(
        @"\b(?:WAL|HTTPS|HTTP|JSON|AI|API|OpenAI|Ollama|Windows|OneDrive|FolderAtlas|UTF-8|CLI|URL)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static string Format(Exception error) => error switch
    {
        AiExplanationException => error.Message,
        UnauthorizedAccessException or SecurityException =>
            "沒有權限開啟這個位置（通常是系統或其他帳號保護的資料夾）。你還是可以在清單點一下它，在右側寫備註。",
        DirectoryNotFoundException or FileNotFoundException =>
            "找不到這個資料夾或檔案，它可能已經改名、搬移，或所在的磁碟沒有接上。",
        DriveNotFoundException =>
            "找不到這個磁碟，請確認隨身碟或外接硬碟有沒有接上。",
        PathTooLongException =>
            "這個位置的資料夾層數太多或名稱太長，目前無法開啟。",
        SqliteException =>
            "備註資料暫時無法讀取或儲存，請確認檔案未損毀且磁碟還有空間，稍後再試。",
        Win32Exception =>
            "Windows 暫時無法開啟這個項目，請確認它還在原本的位置，或稍後再試。",
        _ when IsUserFacingChinese(error.Message) => error.Message,
        IOException =>
            "暫時無法讀取或儲存，可能有其他程式正在使用，或磁碟沒有接好。請稍後再試。",
        ArgumentException =>
            "無法開啟這個位置或連結，請換一個試試。",
        _ => "剛才的操作沒有成功，請稍後再試一次。"
    };

    // 英文系統錯誤可能夾帶中文檔名，所以排除常見已知技術詞後若仍含英文字母，即視為系統英文錯誤並轉換。
    private static bool IsUserFacingChinese(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.Any(ch => ch is >= '\u4E00' and <= '\u9FFF'))
            return false;
        var stripped = AllowedTechnicalTerms.Replace(text, "");
        return !stripped.Any(char.IsAsciiLetter);
    }
}
