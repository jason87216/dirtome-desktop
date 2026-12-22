using System.Net;
using System.Text.Json;
using FolderAtlas.Core.Ai;
using FolderAtlas.Core.Settings;

namespace FolderAtlas.Core.Tests;

public class AiClientTests
{
    private static readonly AppSettings OpenAi = new() { AiMode = AiConnectionMode.OpenAiCompatible };
    private static readonly AppSettings Ollama = new() { AiMode = AiConnectionMode.Ollama };

    private sealed class Handler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return send(request);
        }
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    [Fact]
    public async Task OpenAiRequestAndModelCheck()
    {
        using var http = new HttpClient(new Handler(async request =>
        {
            Assert.Equal("Bearer sample", request.Headers.Authorization?.ToString());
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/v1/models", request.RequestUri!.AbsolutePath);
                return Json("""{"data":[]}""");
            }
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://api.openai.com/v1/chat/completions", request.RequestUri!.AbsoluteUri);
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync());
            Assert.Equal(OpenAi.OpenAiModel, body.GetProperty("model").GetString());
            Assert.Equal("system", body.GetProperty("messages")[0].GetProperty("role").GetString());
            Assert.Equal("提問", body.GetProperty("messages")[1].GetProperty("content").GetString());
            return Json("""{"choices":[{"message":{"content":"說明"}}]}""");
        }));
        var client = new HttpAiExplanationClient(http);
        Assert.Equal("說明", await client.AskAsync(OpenAi, "sample", "提問", default));
        Assert.True((await client.TestConnectionAsync(OpenAi, "sample", default)).Succeeded);
    }

    [Theory]
    [InlineData(401, "金鑰")]
    [InlineData(404, "模型")]
    [InlineData(429, "429")]
    [InlineData(200, "回覆")]
    public async Task NoErrorBodyLeaks(int status, string hint)
    {
        using var http = new HttpClient(new Handler(_ => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)
            { Content = new StringContent("sensitive") })));
        var ex = await Assert.ThrowsAsync<AiExplanationException>(() =>
            new HttpAiExplanationClient(http).AskAsync(OpenAi, "sample", "問", default));
        Assert.Contains(hint, ex.Message);
        Assert.DoesNotContain("sensitive", ex.Message);
    }

    [Fact]
    public async Task OllamaChatAndTagsNeverSendAuthorization()
    {
        using var http = new HttpClient(new Handler(async request =>
        {
            Assert.Null(request.Headers.Authorization);
            if (request.Method == HttpMethod.Get)
            {
                Assert.Equal("/api/tags", request.RequestUri!.AbsolutePath);
                return Json("""{"models":[{"name":"qwen2.5:7b"},{"name":"example:latest"}]}""");
            }
            Assert.Equal("/api/chat", request.RequestUri!.AbsolutePath);
            var body = JsonSerializer.Deserialize<JsonElement>(await request.Content!.ReadAsStringAsync());
            Assert.False(body.GetProperty("stream").GetBoolean());
            Assert.Equal(Ollama.OllamaModel, body.GetProperty("model").GetString());
            Assert.Equal("問題", body.GetProperty("messages")[1].GetProperty("content").GetString());
            return Json("""{"message":{"content":"本機回覆"}}""");
        }));
        var client = new HttpAiExplanationClient(http);
        Assert.Equal("本機回覆", await client.AskAsync(Ollama, "ignored", "問題", default));
        var test = await client.TestConnectionAsync(Ollama, null, default);
        Assert.True(test.Succeeded);
        Assert.Equal(new[] { "qwen2.5:7b", "example:latest" }, test.Models);
        Assert.False((await client.TestConnectionAsync(Ollama with { OllamaModel = "missing" }, null, default)).Succeeded);
    }

    [Fact]
    public async Task ConnectionFailuresTimeoutAndCancellation()
    {
        using var http = new HttpClient(new Handler(_ => throw new HttpRequestException()));
        var result = await new HttpAiExplanationClient(http).TestConnectionAsync(Ollama, null, default);
        Assert.False(result.Succeeded);
        Assert.Contains("啟動", result.Message);
        using var timeout = new HttpClient(new Handler(_ => throw new TaskCanceledException()));
        var client = new HttpAiExplanationClient(timeout);
        Assert.Contains("逾時", (await client.TestConnectionAsync(OpenAi, "sample", default)).Message);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.AskAsync(Ollama, null, "問題", new CancellationToken(true)));
    }

    [Fact]
    public async Task UnsafeUrlsAndMissingKeyFailBeforeNetwork()
    {
        using var http = new HttpClient(new Handler(_ => throw new InvalidOperationException()));
        var client = new HttpAiExplanationClient(http);
        foreach (var url in new[] { "file:///sample", "http://localhost.example.org", "http://localhost@remote.test",
            "http://example.org", "https://example.org/?key=sample" })
            Assert.False((await client.TestConnectionAsync(OpenAi with { OpenAiBaseUrl = url }, "sample", default)).Succeeded);
        Assert.False((await client.TestConnectionAsync(Ollama with { OllamaBaseUrl = "ftp://localhost" }, null, default)).Succeeded);
        Assert.Contains("金鑰", (await client.TestConnectionAsync(OpenAi, null, default)).Message);
        foreach (var host in new[] { "localhost", "127.0.0.1" })
            Assert.Equal(host, HttpAiExplanationClient.ValidateBaseUrl($"http://{host}:9000", OpenAi.AiMode).Host);
    }
}
