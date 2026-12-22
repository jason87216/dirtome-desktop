namespace FolderAtlas.Core.Rules;

public enum SafetyLight { Green = 1, Yellow, White, Red }

public sealed record Facts(string RequiredBy, string UserData, string Recovery)
{
    public bool IsValid => RequiredBy is "system" or "program" or "none" or "unknown"
        && UserData is "true" or "false" or "unknown"
        && Recovery is "automatic" or "manual" or "impossible" or "unknown";
}

public sealed record DeriveResult(SafetyLight Light, string ReasonCode, bool Incomplete = false);

public static class SafetyLightDeriver
{
    public static DeriveResult DeriveLight(Facts facts, bool hardProtected = false)
    {
        if (hardProtected) return new(SafetyLight.Red, "HARD_PROTECTED");
        if (!facts.IsValid) return new(SafetyLight.White, "INVALID_FACTS", true);
        var (requiredBy, data, recovery) = facts;
        var unknown = requiredBy == "unknown" || data == "unknown" || recovery == "unknown";
        if (requiredBy == "system") return new(SafetyLight.Red, "REQUIRED_SYSTEM", unknown);
        if (requiredBy == "program") return new(SafetyLight.Red, "REQUIRED_PROGRAM", unknown);
        if (data == "true" && recovery is "impossible" or "unknown")
            return new(SafetyLight.Red, "USER_DATA_LOSS", unknown);
        if (unknown) return new(SafetyLight.White, "INSUFFICIENT_FACTS", true);
        return (data, recovery) switch
        {
            ("false", "automatic") => new(SafetyLight.Green, "AUTO_REBUILD"),
            ("true", "manual") => new(SafetyLight.Yellow, "RECOVERABLE_USER_DATA"),
            ("true", "automatic") => new(SafetyLight.Yellow, "CONTRADICTORY_FACTS"),
            ("false", "manual") => new(SafetyLight.Yellow, "MANUAL_REBUILD"),
            _ => new(SafetyLight.Yellow, "NOT_RECOVERABLE")
        };
    }
}
