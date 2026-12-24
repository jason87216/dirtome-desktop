using System.Windows.Input;
using DirTome.Core.Probe;
using DirTome.Core.Rules;
using DirTome.Core.Services;
using DirTome.Core.Storage;

namespace DirTome.App.ViewModels;

public sealed record HotspotItemViewModel(string Title, string? Path, ICommand Command, string Key = "", ICommand? RemoveCommand = null);
public sealed record BreadcrumbItemViewModel(string Title, string Path, ICommand Command);
public sealed record TagFilterItemViewModel(string Tag, int Count, bool IsSelected, ICommand Command);

public sealed class AtlasEntryViewModel(AtlasItemSnapshot snapshot, bool allowAiLight = false) : ObservableObject
{
    private bool _allowAiLight = allowAiLight;
    public AtlasItemSnapshot Snapshot { get; private set; } = snapshot;
    public long? ItemId => Snapshot.Note?.ItemId;
    public string Path => Snapshot.NormalizedPath;
    public string DisplayName => Snapshot.DisplayName;
    public AtlasItemType ItemType => Snapshot.ItemType;
    public BrowseZone Zone => Snapshot.Zone;
    public bool IsFolder => ItemType == AtlasItemType.Folder;
    public bool CanEnter => Snapshot.CanEnter;
    public bool IsMissing => Snapshot.IsMissing;
    public bool IsHidden => Snapshot.IsHidden;
    public bool IsReparsePoint => Snapshot.IsReparsePoint;
    public bool IsCloudPlaceholder => Snapshot.IsCloudPlaceholder;
    public DateTimeOffset? LastModifiedUtc => Snapshot.LastModifiedUtc;
    public long? FileSizeBytes => Snapshot.FileSizeBytes;
    public string FileExtension => IsFolder ? "" : System.IO.Path.GetExtension(DisplayName);
    public string NoteText { get; private set; } = snapshot.Note?.NoteText ?? "";
    public IReadOnlyList<string> Tags { get; private set; } = snapshot.Note?.Tags ?? [];
    public bool HasNote => !string.IsNullOrWhiteSpace(NoteText) || Tags.Count > 0;
    public string NotePreview => NoteText.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0) ?? "";
    public AiRecord? AiRecord => Snapshot.AiRecord;
    public bool HasAiRecord => AiRecord != null;
    public string? AiSummaryLine => ExtractSummaryLine(AiRecord?.ResponseText);
    public bool PreferAiPurpose => AiRecord?.PreferAiPurpose == true;
    public bool PreferAiLight => AiRecord?.PreferAiLight == true;
    public SafetyLight? AiSuggestedLight => AiRecord?.SuggestedLight;
    public bool IsUsingAiLight => _allowAiLight && IsFolder && PreferAiLight && AiSuggestedLight.HasValue;
    public SafetyLight EffectiveSafetyLight => IsUsingAiLight ? AiSuggestedLight!.Value : SafetyLight;
    public bool EffectiveHasLight => IsFolder && EffectiveSafetyLight != SafetyLight.White;
    public bool ShowAiSummaryInList => !string.IsNullOrEmpty(AiSummaryLine)
        && (string.IsNullOrEmpty(RuleName) || PreferAiPurpose);

    internal void SetAllowAiLight(bool allow)
    {
        if (_allowAiLight == allow) return;
        _allowAiLight = allow;
        Changed(nameof(IsUsingAiLight));
        Changed(nameof(EffectiveSafetyLight));
        Changed(nameof(EffectiveHasLight));
    }

    internal static string? ExtractSummaryLine(string? responseText)
    {
        if (string.IsNullOrWhiteSpace(responseText)) return null;
        string? fallback = null;
        foreach (var raw in responseText.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || IsDivider(line)) continue;
            var isHeading = line.StartsWith('#');
            var cleaned = CleanMarkdownLine(line);
            if (cleaned.Length == 0) continue;
            fallback ??= cleaned;
            if (!isHeading) return cleaned;
        }
        return fallback;
    }

    private static bool IsDivider(string line) =>
        line.Length >= 3 && line.All(ch => ch is '-' or '=' or '*' or '_' or ' ');

    private static string CleanMarkdownLine(string line)
    {
        var text = line.TrimStart('#', ' ', '\t', '-', '*', '•', '>');
        text = text.Replace("**", "", StringComparison.Ordinal)
            .Replace("__", "", StringComparison.Ordinal)
            .Replace("`", "", StringComparison.Ordinal)
            .Trim();
        return text;
    }

    internal void SetAiRecord(AiRecord? record)
    {
        Snapshot = Snapshot with { AiRecord = record };
        Changed(nameof(Snapshot));
        Changed(nameof(AiRecord));
        Changed(nameof(HasAiRecord));
        Changed(nameof(AiSummaryLine));
        Changed(nameof(PreferAiPurpose));
        Changed(nameof(PreferAiLight));
        Changed(nameof(AiSuggestedLight));
        Changed(nameof(IsUsingAiLight));
        Changed(nameof(EffectiveSafetyLight));
        Changed(nameof(EffectiveHasLight));
        Changed(nameof(ShowAiSummaryInList));
    }

    public bool HasLight => IsFolder && SafetyLight != SafetyLight.White;
    public SafetyLight SafetyLight => Snapshot.Evaluation.Light;
    public string ReasonCode => Snapshot.Evaluation.ReasonCode;
    public string? RuleName => Snapshot.Evaluation.PrimaryRule?.Text.Name;
    public string? Purpose => Snapshot.Evaluation.PrimaryRule?.Text.Purpose;
    public ProbeHit? ProbeHit => Snapshot.ProbeHit;
    public string? ParentHint => Snapshot.Evaluation.ParentHint;
    internal long Revision { get; private set; }

    internal void Edit(string text, IReadOnlyList<string> tags)
    {
        NoteText = text;
        Tags = tags;
        Revision++;
        Changed(nameof(NoteText));
        Changed(nameof(Tags));
        Changed(nameof(HasNote));
        Changed(nameof(NotePreview));
    }

    internal void Saved(NotedItem? note)
    {
        Snapshot = Snapshot with { Note = note };
        Changed(nameof(Snapshot));
        Changed(nameof(ItemId));
    }
}
