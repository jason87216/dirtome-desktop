using System.Windows.Input;
using FolderAtlas.Core.Probe;
using FolderAtlas.Core.Rules;
using FolderAtlas.Core.Services;
using FolderAtlas.Core.Storage;

namespace FolderAtlas.App.ViewModels;

public sealed record HotspotItemViewModel(string Title, string? Path, ICommand Command, string Key = "", ICommand? RemoveCommand = null);
public sealed record BreadcrumbItemViewModel(string Title, string Path, ICommand Command);
public sealed record TagFilterItemViewModel(string Tag, int Count, bool IsSelected, ICommand Command);

public sealed class AtlasEntryViewModel(AtlasItemSnapshot snapshot) : ObservableObject
{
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
    public string? AiSummaryLine => AiRecord?.ResponseText.Split('\n')
        .Select(line => line.Trim()).FirstOrDefault(line => line.Length > 0);

    internal void SetAiRecord(AiRecord? record)
    {
        Snapshot = Snapshot with { AiRecord = record };
        Changed(nameof(Snapshot));
        Changed(nameof(AiRecord));
        Changed(nameof(HasAiRecord));
        Changed(nameof(AiSummaryLine));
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
