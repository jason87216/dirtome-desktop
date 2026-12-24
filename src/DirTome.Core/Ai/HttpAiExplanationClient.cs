using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using DirTome.Core.Settings;

namespace DirTome.Core.Ai;

public sealed record ConnectionTestResult(bool Succeeded, string Message, IReadOnlyList<string> Models);
public sealed class AiExplanationException(string message) : Exception(message);

public interface IAiExplanationClient
{
    Task<string> AskAsync(AppSettings settings, string? apiKey, string prompt, CancellationToken ct);
    Task<ConnectionTestResult> TestConnectionAsync(AppSettings settings, string? apiKey, CancellationToken ct);
}

public sealed class HttpAiExplanationClient(HttpClient? client = null, LocalAgentAiClient? localAgent = null) : IAiExplanationClient
{
    private static readonly HttpClient Shared = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly LocalAgentAiClient _localAgent = localAgent ?? new LocalAgentAiClient();

    public static Uri ValidateBaseUrl(string url, AiConnectionMode mode)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host.Length == 0
            || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0
            || uri.Scheme != "https" && !(uri.Scheme == "http"
                && (mode == AiConnectionMode.Ollama || uri.Host is "localhost" or "127.0.0.1")))
            throw new AiExplanationException(mode == AiConnectionMode.Ollama
                ? "請填寫 HTTP 或 HTTPS 的 Ollama 服務網址。" : "請填寫 HTTPS 服務網址。只有本機服務可用 HTTP。");
        return uri;
    }

    public async Task<string> AskAsync(AppSettings settings, string? apiKey, string prompt, CancellationToken ct)
    {
        if (settings.AiMode == AiConnectionMode.LocalAgent)
            return await _localAgent.AskAsync(settings.LocalAgent, settings.LocalAgentExecutablePath, prompt, ct).ConfigureAwait(false);
        var root = await SendAsync(settings, apiKey, prompt, ct).ConfigureAwait(false);
        if (settings.AiMode == AiConnectionMode.OpenAiCompatible)
        {
            if (Field(root, "choices") is not { ValueKind: JsonValueKind.Array } choices || choices.GetArrayLength() == 0)
                throw InvalidResponse();
            root = choices[0];
        }
        var content = Field(Field(root, "message"), "content");
        if (content.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(content.GetString()))
            throw InvalidResponse();
        return content.GetString()!.Trim();
    }

    public async Task<ConnectionTestResult> TestConnectionAsync(AppSettings settings, string? apiKey, CancellationToken ct)
    {
        if (settings.AiMode == AiConnectionMode.LocalAgent)
            return await _localAgent.TestConnectionAsync(settings.LocalAgent, settings.LocalAgentExecutablePath).ConfigureAwait(false);
        try
        {
            var root = await SendAsync(settings, apiKey, null, ct).ConfigureAwait(false);
            if (settings.AiMode == AiConnectionMode.OpenAiCompatible)
            {
                if (Field(root, "data").ValueKind != JsonValueKind.Array) throw InvalidResponse();
                return new(true, "已連上服務，金鑰可用。", []);
            }
            if (Field(root, "models") is not { ValueKind: JsonValueKind.Array } models) throw InvalidResponse();
            var names = models.EnumerateArray().Select(x => Field(x, "name"))
                .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray();
            var found = names.Contains(settings.OllamaModel) || names.Contains(settings.OllamaModel + ":latest");
            return new(found, found ? "已連上 Ollama，指定的模型可以使用。" : "已連上 Ollama，請下載或選擇可用的模型。", names);
        }
        catch (AiExplanationException ex) { return new(false, ex.Message, []); }
    }

    private static JsonElement Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var field) ? field : default;

    private static AiExplanationException InvalidResponse() => new("無法讀取服務回覆，請確認服務網址與模型。");

    private async Task<JsonElement> SendAsync(AppSettings settings, string? key, string? prompt, CancellationToken ct)
    {
        var openAi = settings.AiMode == AiConnectionMode.OpenAiCompatible;
        if (!openAi && settings.AiMode != AiConnectionMode.Ollama)
            throw new AiExplanationException("請先選擇直連服務。");
        var url = ValidateBaseUrl(openAi ? settings.OpenAiBaseUrl : settings.OllamaBaseUrl, settings.AiMode);
        var endpoint = openAi ? (prompt == null ? "models" : "chat/completions")
            : (prompt == null ? "api/tags" : "api/chat");
        using var request = new HttpRequestMessage(prompt == null ? HttpMethod.Get : HttpMethod.Post,
            url.AbsoluteUri.TrimEnd('/') + "/" + endpoint);
        if (openAi)
        {
            if (string.IsNullOrWhiteSpace(key)) throw new AiExplanationException("請先在設定中填入 API 金鑰。");
            if (key.Any(ch => ch <= ' ' || ch > '~')) throw new AiExplanationException("金鑰格式不正確。");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        }
        if (prompt != null)
        {
            var model = openAi ? settings.OpenAiModel : settings.OllamaModel;
            if (string.IsNullOrWhiteSpace(model)) throw new AiExplanationException("請先填寫模型名稱。");
            var messages = new[]
            {
                new { role = "system", content = "請用繁體中文純文字精簡解釋檔案與資料夾用途，不要使用 Markdown 標題，不要建議刪除或判定安全燈號。" },
                new { role = "user", content = prompt }
            };
            request.Content = openAi ? JsonContent.Create(new { model, messages })
                : JsonContent.Create(new { model, messages, stream = false });
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        try
        {
            using var response = await (client ?? Shared).SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                throw new AiExplanationException(response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "無法通過驗證，請確認金鑰與使用權限。",
                    HttpStatusCode.NotFound => "找不到服務或模型，請確認網址和模型名稱。",
                    _ => $"服務暫時無法回應（{(int)response.StatusCode}），請稍後重試。"
                });
            var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token).ConfigureAwait(false);
            return JsonSerializer.Deserialize<JsonElement>(bytes);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new AiExplanationException("等候服務回應逾時，請稍後重試。"); }
        catch (HttpRequestException)
        { throw new AiExplanationException(openAi ? "無法連線，請確認網路與服務網址。" : "無法連上 Ollama，請確認服務已啟動及網址正確。"); }
        catch (JsonException) { throw InvalidResponse(); }
    }
}
