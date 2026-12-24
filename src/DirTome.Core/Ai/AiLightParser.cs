using System.Text.RegularExpressions;
using DirTome.Core.Rules;

namespace DirTome.Core.Ai;

public static partial class AiLightParser
{
    [GeneratedRegex(@"^\s*(?:安全)?燈號\s*[:：]\s*(?<val>紅燈|黃燈|綠燈|白燈|紅|黃|綠|白|red|yellow|green|white)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LightLinePattern();

    public static SafetyLight? ParseToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "red" or "紅" or "紅燈" or "請保留" => SafetyLight.Red,
            "yellow" or "黃" or "黃燈" or "要留意" => SafetyLight.Yellow,
            "green" or "綠" or "綠燈" or "會自動重建" => SafetyLight.Green,
            "white" or "白" or "白燈" or "還不清楚" => SafetyLight.White,
            _ => null
        };
    }

    public static string ExtractFromResponse(string rawText, out SafetyLight? suggestedLight)
    {
        suggestedLight = null;
        if (string.IsNullOrWhiteSpace(rawText)) return "";
        var lines = rawText.Replace("\r\n", "\n").Split('\n').ToList();
        for (var i = lines.Count - 1; i >= 0; i--)
        {
            var trimmed = lines[i].Trim();
            if (trimmed.Length == 0) continue;
            var match = LightLinePattern().Match(trimmed);
            if (match.Success)
            {
                suggestedLight = ParseToken(match.Groups["val"].Value);
                lines.RemoveAt(i);
            }
            break;
        }
        return string.Join("\n", lines).Trim();
    }
}
