using System.Diagnostics;
using System.Text;
using DirTome.Core.Settings;
using DirTome.Core.Win32;

namespace DirTome.Core.Ai;

public sealed record LocalAgentExecutable(LocalAgentKind Kind, string DisplayName, string ExecutablePath);

public sealed class LocalAgentAiClient
{
    public const int MaxOutputBytes = 4 * 1024 * 1024;
    private static readonly string[] Extensions = [".exe", ".cmd", ".bat"];
    private readonly Func<string?> _getPathEnv;
    private readonly Func<string, bool> _isSafeFile;
    private readonly Func<LocalAgentExecutable, string, CancellationToken, Task<string>> _runner;

    public LocalAgentAiClient(
        Func<string?>? getPathEnv = null,
        Func<string, bool>? isSafeFile = null,
        Func<LocalAgentExecutable, string, CancellationToken, Task<string>>? runner = null)
    {
        _getPathEnv = getPathEnv ?? (() => Environment.GetEnvironmentVariable("PATH"));
        _isSafeFile = isSafeFile ?? DefaultIsSafeFile;
        _runner = runner ?? RunProcessAsync;
    }

    public static string DisplayNameOf(LocalAgentKind kind) => kind switch
    {
        LocalAgentKind.Antigravity => "Antigravity (agy)",
        LocalAgentKind.Claude => "Claude Code",
        LocalAgentKind.Codex => "Codex",
        LocalAgentKind.Gemini => "Gemini CLI",
        _ => "自動偵測"
    };

    public IReadOnlyList<LocalAgentExecutable> DetectAvailable()
    {
        var list = new List<LocalAgentExecutable>();
        if (FindOnPath("agy") is { } agy) list.Add(new(LocalAgentKind.Antigravity, DisplayNameOf(LocalAgentKind.Antigravity), agy));
        if (FindOnPath("claude") is { } claude) list.Add(new(LocalAgentKind.Claude, DisplayNameOf(LocalAgentKind.Claude), claude));
        if (FindOnPath("codex") is { } codex) list.Add(new(LocalAgentKind.Codex, DisplayNameOf(LocalAgentKind.Codex), codex));
        if (FindOnPath("gemini") is { } gemini) list.Add(new(LocalAgentKind.Gemini, DisplayNameOf(LocalAgentKind.Gemini), gemini));
        return list;
    }

    public LocalAgentExecutable? Resolve(LocalAgentKind preferred, string? customExecutablePath = null) =>
        TryResolve(preferred, customExecutablePath, out _);

    private LocalAgentExecutable? TryResolve(LocalAgentKind preferred, string? customExecutablePath, out string? customError)
    {
        customError = null;
        if (!string.IsNullOrWhiteSpace(customExecutablePath))
        {
            var raw = customExecutablePath.Trim();
            if (raw.Length >= 2 && raw[0] == '"' && raw[^1] == '"') raw = raw[1..^1].Trim();
            if (raw.Contains('%')) raw = Environment.ExpandEnvironmentVariables(raw).Trim();
            string full;
            try
            {
                if (!Path.IsPathFullyQualified(raw))
                {
                    customError = "手動指定的助理執行檔請填寫完整本機路徑。";
                    return null;
                }
                full = Path.GetFullPath(raw);
            }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
            {
                customError = "無法辨識手動指定的助理執行檔路徑。";
                return null;
            }
            if (!_isSafeFile(full))
            {
                customError = "找不到手動指定的助理執行檔，或是檔案屬於連結／僅限雲端而無法執行。";
                return null;
            }
            var kind = preferred != LocalAgentKind.Auto ? preferred : InferKindFromFileName(Path.GetFileNameWithoutExtension(full));
            if (kind == LocalAgentKind.Auto)
            {
                customError = "無法從檔名判斷助理類型，請在上方一併選擇對應的助理（Antigravity／Claude Code／Codex／Gemini CLI）。";
                return null;
            }
            return new(kind, DisplayNameOf(kind), full);
        }

        var available = DetectAvailable();
        return preferred switch
        {
            LocalAgentKind.Antigravity => available.FirstOrDefault(a => a.Kind == LocalAgentKind.Antigravity),
            LocalAgentKind.Claude => available.FirstOrDefault(a => a.Kind == LocalAgentKind.Claude),
            LocalAgentKind.Codex => available.FirstOrDefault(a => a.Kind == LocalAgentKind.Codex),
            LocalAgentKind.Gemini => available.FirstOrDefault(a => a.Kind == LocalAgentKind.Gemini),
            _ => available.FirstOrDefault()
        };
    }

    private static LocalAgentKind InferKindFromFileName(string name)
    {
        if (name.Contains("agy", StringComparison.OrdinalIgnoreCase)
            || name.Contains("antigravity", StringComparison.OrdinalIgnoreCase)) return LocalAgentKind.Antigravity;
        if (name.Contains("claude", StringComparison.OrdinalIgnoreCase)) return LocalAgentKind.Claude;
        if (name.Contains("codex", StringComparison.OrdinalIgnoreCase)) return LocalAgentKind.Codex;
        if (name.Contains("gemini", StringComparison.OrdinalIgnoreCase)) return LocalAgentKind.Gemini;
        return LocalAgentKind.Auto;
    }

    public Task<ConnectionTestResult> TestConnectionAsync(LocalAgentKind preferred, string? customExecutablePath = null)
    {
        var available = DetectAvailable();
        var chosen = TryResolve(preferred, customExecutablePath, out var customError);
        var names = available.Select(a => a.DisplayName).ToArray();
        if (chosen != null)
        {
            var sourceNote = !string.IsNullOrWhiteSpace(customExecutablePath)
                ? "（使用手動指定路徑）"
                : available.Count > 1 ? $"（本機共找到：{string.Join("、", names)}）" : "";
            return Task.FromResult(new ConnectionTestResult(true,
                $"已偵測到本機 {chosen.DisplayName}，可以直接提問，不用填金鑰{sourceNote}。", names));
        }
        if (customError != null) return Task.FromResult(new ConnectionTestResult(false, customError, names));

        var missing = preferred switch
        {
            LocalAgentKind.Antigravity => "找不到本機的 Antigravity（agy）。請確認已安裝並加入 PATH，或在下方手動貼上執行檔路徑。",
            LocalAgentKind.Claude => "找不到本機的 Claude Code（claude）。請確認已安裝並加入 PATH，或在下方手動貼上執行檔路徑。",
            LocalAgentKind.Codex => "找不到本機的 Codex（codex）。請確認已安裝並加入 PATH，或在下方手動貼上執行檔路徑。",
            LocalAgentKind.Gemini => "找不到本機的 Gemini CLI（gemini）。請確認已安裝並加入 PATH，或在下方手動貼上執行檔路徑。",
            _ => "這台電腦目前沒有偵測到 Antigravity、Claude Code、Codex 或 Gemini CLI。你可以手動貼上執行檔路徑，或改用其他連線方式。"
        };
        return Task.FromResult(new ConnectionTestResult(false, missing, names));
    }

    public Task<string> AskAsync(LocalAgentKind preferred, string prompt, CancellationToken ct) =>
        AskAsync(preferred, null, prompt, ct);

    public async Task<string> AskAsync(LocalAgentKind preferred, string? customExecutablePath, string prompt, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            throw new AiExplanationException("提問內容是空的。");
        var chosen = TryResolve(preferred, customExecutablePath, out var customError)
            ?? throw new AiExplanationException(customError ?? preferred switch
            {
                LocalAgentKind.Antigravity => "找不到本機的 Antigravity（agy），請確認已安裝或手動指定路徑。",
                LocalAgentKind.Claude => "找不到本機的 Claude Code（claude），請確認已安裝或手動指定路徑。",
                LocalAgentKind.Codex => "找不到本機的 Codex（codex），請確認已安裝或手動指定路徑。",
                LocalAgentKind.Gemini => "找不到本機的 Gemini CLI（gemini），請確認已安裝或手動指定路徑。",
                _ => "找不到本機的 AI 助理（Antigravity／Claude Code／Codex／Gemini CLI），請先安裝或手動指定執行檔路徑。"
            });
        var answer = await _runner(chosen, prompt, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(answer))
            throw new AiExplanationException($"本機 {chosen.DisplayName} 沒有回傳內容，請稍後再試或檢查登入狀態。");
        return answer.Trim();
    }

    private string? FindOnPath(string commandName)
    {
        var pathEnv = _getPathEnv();
        if (string.IsNullOrWhiteSpace(pathEnv)) return null;
        foreach (var rawDir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var dir = rawDir.Trim('"');
            if (string.IsNullOrWhiteSpace(dir)) continue;
            foreach (var ext in Extensions)
            {
                string candidate;
                try { candidate = Path.GetFullPath(Path.Combine(dir, commandName + ext)); }
                catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
                if (_isSafeFile(candidate)) return candidate;
            }
        }
        return null;
    }

    private static bool DefaultIsSafeFile(string path) =>
        Win32FileMetadata.Read(path, out var missing) is { IsReparsePoint: false, IsCloudPlaceholder: false, IsDirectory: false }
        && !missing;

    private static async Task<string> RunProcessAsync(LocalAgentExecutable agent, string prompt, CancellationToken ct)
    {
        var workDir = Path.Combine(Path.GetTempPath(), "DirTome-agent-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(workDir);
        var codexOutput = Path.Combine(workDir, "reply.txt");
        try
        {
            var psi = BuildStartInfo(agent, workDir, codexOutput);
            using var process = new Process { StartInfo = psi };
            try
            {
                if (!process.Start())
                    throw new AiExplanationException($"無法啟動本機 {agent.DisplayName}。");
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
            {
                throw new AiExplanationException($"無法啟動本機 {agent.DisplayName}，請確認執行檔可正常執行。");
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(180));
            using var killReg = timeout.Token.Register(() =>
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch { }
            });

            var stdoutTask = ReadLimitedAsync(process.StandardOutput, MaxOutputBytes, timeout.Token);
            var stderrTask = ReadLimitedAsync(process.StandardError, 64 * 1024, timeout.Token);

            var fullPrompt = "請只根據以下提供的文字資料，用繁體中文純文字精簡回答，不要使用 Markdown 標題，不要嘗試存取本機檔案，也不要建議刪除或判定可安全刪除。\n\n" + prompt;
            await using (var writer = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false), leaveOpen: false))
            {
                await writer.WriteAsync(fullPrompt.AsMemory(), timeout.Token).ConfigureAwait(false);
                await writer.FlushAsync(timeout.Token).ConfigureAwait(false);
            }

            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            var stdout = await stdoutTask.ConfigureAwait(false);
            _ = await stderrTask.ConfigureAwait(false);

            if (process.ExitCode != 0)
                throw new AiExplanationException($"本機 {agent.DisplayName} 回傳錯誤（代碼 {process.ExitCode}），請確認已登入且額度足夠。");

            if (agent.Kind == LocalAgentKind.Codex && File.Exists(codexOutput))
            {
                var fileInfo = new FileInfo(codexOutput);
                if (fileInfo.Length > MaxOutputBytes)
                    throw new AiExplanationException($"本機 {agent.DisplayName} 回覆內容超過上限。");
                var text = await File.ReadAllTextAsync(codexOutput, new UTF8Encoding(false), timeout.Token).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }
            return stdout;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AiExplanationException($"等候本機 {agent.DisplayName} 回應逾時，請改用較小資料夾或稍後再試。");
        }
        finally
        {
            try { Directory.Delete(workDir, recursive: true); }
            catch { }
        }
    }

    internal static ProcessStartInfo BuildStartInfo(LocalAgentExecutable agent, string workDir, string codexOutputFile)
    {
        var ext = Path.GetExtension(agent.ExecutablePath);
        var isBatch = ext.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
            || ext.Equals(".bat", StringComparison.OrdinalIgnoreCase);

        var psi = new ProcessStartInfo
        {
            WorkingDirectory = workDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        if (!isBatch)
        {
            psi.FileName = agent.ExecutablePath;
            switch (agent.Kind)
            {
                case LocalAgentKind.Antigravity:
                    psi.ArgumentList.Add("--print");
                    psi.ArgumentList.Add("--sandbox");
                    psi.ArgumentList.Add("--mode");
                    psi.ArgumentList.Add("plan");
                    psi.ArgumentList.Add("--disable-slash-commands");
                    psi.ArgumentList.Add("--effort");
                    psi.ArgumentList.Add("low");
                    psi.ArgumentList.Add("--input-format");
                    psi.ArgumentList.Add("text");
                    psi.ArgumentList.Add("--output-format");
                    psi.ArgumentList.Add("text");
                    break;
                case LocalAgentKind.Claude:
                    psi.ArgumentList.Add("--print");
                    psi.ArgumentList.Add("--tools");
                    psi.ArgumentList.Add("");
                    psi.ArgumentList.Add("--disable-slash-commands");
                    psi.ArgumentList.Add("--no-session-persistence");
                    break;
                case LocalAgentKind.Gemini:
                    psi.ArgumentList.Add("--prompt");
                    psi.ArgumentList.Add("");
                    break;
                default:
                    psi.ArgumentList.Add("exec");
                    psi.ArgumentList.Add("--sandbox");
                    psi.ArgumentList.Add("read-only");
                    psi.ArgumentList.Add("--ephemeral");
                    psi.ArgumentList.Add("--skip-git-repo-check");
                    psi.ArgumentList.Add("--output-last-message");
                    psi.ArgumentList.Add(codexOutputFile);
                    psi.ArgumentList.Add("-");
                    break;
            }
            return psi;
        }

        if (agent.ExecutablePath.IndexOfAny(['"', '&', '|', '<', '>', '^', '%', '!']) >= 0
            || codexOutputFile.IndexOfAny(['"', '&', '|', '<', '>', '^', '%', '!']) >= 0)
            throw new AiExplanationException($"無法安全執行本機 {agent.DisplayName} 的路徑。");

        psi.FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var inner = agent.Kind switch
        {
            LocalAgentKind.Antigravity => $"\"{agent.ExecutablePath}\" --print --sandbox --mode plan --disable-slash-commands --effort low --input-format text --output-format text",
            LocalAgentKind.Claude => $"\"{agent.ExecutablePath}\" --print --tools \"\" --disable-slash-commands --no-session-persistence",
            LocalAgentKind.Gemini => $"\"{agent.ExecutablePath}\" --prompt \"\"",
            _ => $"\"{agent.ExecutablePath}\" exec --sandbox read-only --ephemeral --skip-git-repo-check --output-last-message \"{codexOutputFile}\" -"
        };
        psi.Arguments = $"/d /s /c \"{inner}\"";
        return psi;
    }

    private static async Task<string> ReadLimitedAsync(StreamReader reader, int maxBytes, CancellationToken ct)
    {
        var sb = new StringBuilder();
        var buffer = new char[4096];
        var approxBytes = 0;
        while (true)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(), ct).ConfigureAwait(false);
            if (read <= 0) break;
            approxBytes += Encoding.UTF8.GetByteCount(buffer, 0, read);
            if (approxBytes > maxBytes)
                throw new AiExplanationException("本機 AI 助理回覆內容過長，已停止讀取。");
            sb.Append(buffer, 0, read);
        }
        return sb.ToString();
    }
}
