using System.Collections;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;
using DirTome.App.ViewModels;
using DirTome.Core.Win32;

namespace DirTome.App.Presentation;

/// <summary>畫面文案一律來自 Resources/Strings.zh-TW.xaml，轉換器只負責挑選與套用。</summary>
internal static class Texts
{
    public static string? Find(string key) => Application.Current?.TryFindResource(key) as string;

    public static string Format(string key, params object[] args) =>
        string.Format(CultureInfo.CurrentCulture, Find(key) ?? "{0}", args);
}

public abstract class OneWayConverter : IValueConverter
{
    public abstract object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture);
    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public abstract class OneWayMultiConverter : IMultiValueConverter
{
    public abstract object? Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture);
    public object[] ConvertBack(object? value, Type[] targetTypes, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>true、非空字串、大於 0 的數量、非空清單或非 null 物件時顯示；Invert 則相反。</summary>
public sealed class VisibilityConverter : OneWayConverter
{
    public bool Invert { get; set; }

    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var present = value switch
        {
            null => false,
            bool flag => flag,
            string text => text.Length > 0,
            int count => count > 0,
            ICollection items => items.Count > 0,
            _ => true
        };
        return present != Invert ? Visibility.Visible : Visibility.Collapsed;
    }
}

public sealed class EqualsConverter : OneWayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Equals(value, parameter);
}

/// <summary>單選鈕與列舉：目前值等於參數時選取，選取時寫回參數。</summary>
public sealed class ChoiceConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => Equals(value, parameter);

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is true ? parameter : Binding.DoNothing;
}

/// <summary>紀錄存的是 UTC，顯示時換成本機時間。</summary>
public sealed class LocalTimeConverter : OneWayConverter
{
    public string Format { get; set; } = "yyyy/M/d HH:mm";

    public override object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DateTimeOffset time ? time.ToLocalTime().ToString(Format, CultureInfo.InvariantCulture) : null;
}

/// <summary>單一檔案的大小。資料夾沒有大小（null），顯示空白，不去計算內容。</summary>
public sealed class FileSizeConverter : OneWayConverter
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB"];

    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not long bytes || bytes < 0) return "";
        var (size, unit) = ((double)bytes, 0);
        // 先四捨五入再比較，避免出現「1024 KB」。
        for (; unit < Units.Length - 1 && Math.Round(size, 1) >= 1024; unit++) size /= 1024;
        return size.ToString("0.#", CultureInfo.InvariantCulture) + " " + Units[unit];
    }
}

/// <summary>寬度達到參數才顯示，空間不夠時先收起按鈕文字。</summary>
public sealed class RoomForConverter : OneWayConverter
{
    public override object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is double width && width >= double.Parse((string)parameter!, CultureInfo.InvariantCulture)
            ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>以「參數＋值」為鍵查文案，例如 Reason. ＋ NO_RULE。查不到時用「參數＋Unknown」。</summary>
public sealed class TextLookupConverter : OneWayConverter
{
    public override object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is null ? null : Texts.Find($"{parameter}{value}") ?? Texts.Find($"{parameter}Unknown");
}

/// <summary>清單第二行：用途說明，或本機比對到的歸屬線索。</summary>
public sealed class EntrySummaryConverter : OneWayConverter
{
    public override object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not AtlasEntryViewModel entry) return null;
        if (entry.Snapshot.Evaluation.InheritedFrom != null) return Texts.Format("Entry.Inherited", entry.RuleName ?? "");
        if (!string.IsNullOrEmpty(entry.RuleName))
            return parameter is "Name" || string.IsNullOrEmpty(entry.Purpose) ? entry.RuleName : entry.Purpose;
        if (!string.IsNullOrEmpty(entry.AiSummaryLine)) return null;
        return entry.ProbeHit is { } hit ? Texts.Format("Entry.Probe", hit.DisplayName) : null;
    }
}

/// <summary>把核心層附規則編號與英文燈號的上層提示，換成一般人看得懂的句子。</summary>
public sealed partial class ParentHintConverter : OneWayConverter
{
    [GeneratedRegex(@"^請整包處理上層：(?<name>.+)（[^（）]+）$")]
    private static partial Regex WholeParent();

    [GeneratedRegex(@"^位於 (?<name>.+)（(red|white|yellow|green)）內，本層無直接規則$")]
    private static partial Regex InsideParent();

    public override object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not string hint) return null;
        if (WholeParent().Match(hint) is { Success: true } whole) return Texts.Format("Parent.Whole", whole.Groups["name"].Value);
        if (InsideParent().Match(hint) is { Success: true } inside) return Texts.Format("Parent.Inside", inside.Groups["name"].Value);
        return hint;
    }
}

public sealed class DisplayPathConverter : OneWayConverter
{
    public override object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        (value as string)?.Replace('/', '\\');
}

/// <summary>[相對路徑, 名稱]：兩者相同（就在最上層）時不顯示路徑，避免同一個名稱出現兩次。</summary>
public sealed class PathBesideNameConverter : OneWayMultiConverter
{
    public override object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [string { Length: > 0 } path, string name] && !path.Equals(name, StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible : Visibility.Collapsed;
}

/// <summary>[標籤, 已貼上的標籤]：是否已選。</summary>
public sealed class ContainsTagConverter : OneWayMultiConverter
{
    public override object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [string tag, IEnumerable<string> tags] && tags.Contains(tag, StringComparer.OrdinalIgnoreCase);
}

/// <summary>[捷徑路徑, 目前路徑, 目前視圖]：左側捷徑是否為目前位置。</summary>
public sealed class CurrentLocationConverter : OneWayMultiConverter
{
    public override object Convert(object?[] values, Type targetType, object? parameter, CultureInfo culture) =>
        values is [string path, string current, AtlasView.Folder]
        && string.Equals(WindowsPathHelper.NormalizePath(path), current, StringComparison.OrdinalIgnoreCase);
}
