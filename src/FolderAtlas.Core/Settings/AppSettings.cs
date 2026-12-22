using System.Text.Json;
using System.Text.Json.Serialization;

namespace FolderAtlas.Core.Settings;

public enum AiConnectionMode { ManualPrompt, OpenAiCompatible, Ollama }

public sealed record AppSettings
{
    public AiConnectionMode AiMode { get; init; } = AiConnectionMode.ManualPrompt;
    public string OpenAiBaseUrl { get; init; } = "https://api.openai.com/v1";
    public string OpenAiModel { get; init; } = "gpt-4o-mini";
    public string OllamaBaseUrl { get; init; } = "http://127.0.0.1:11434";
    public string OllamaModel { get; init; } = "qwen2.5:7b";
    public string? CustomRulesFilePath { get; init; }
}

public interface ISettingsStore
{
    AppSettings Load();
    void Save(AppSettings settings);
}

public sealed class JsonSettingsStore : ISettingsStore
{
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<AiConnectionMode>(allowIntegerValues: false) }
    };
    private readonly string _path;

    public JsonSettingsStore(string? path = null)
    {
        if (path == null)
        {
            var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!Path.IsPathFullyQualified(local)) throw new IOException("找不到本機應用程式資料夾。");
            path = Path.Combine(local, "FolderAtlas", "settings.json");
        }
        _path = Path.GetFullPath(path);
    }

    public AppSettings Load()
    {
        try
        {
            var value = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path), Options);
            if (value is { OpenAiBaseUrl: not null, OpenAiModel: not null, OllamaBaseUrl: not null, OllamaModel: not null }
                && Enum.IsDefined(value.AiMode)) return value;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temp = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(settings, Options));
            File.Move(temp, _path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
