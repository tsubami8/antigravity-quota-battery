using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AntigravityQuotaBattery.Models;

public enum BucketKind
{
    FiveHour,
    Weekly,
    Other
}

public enum PillCompactLevel
{
    FullWithLabels = 0,     // 5h 91% [bat] | 周 98% [bat]
    NoLabels = 1,           // 91% [bat] | 98% [bat]
    BatteriesOnly = 2,      // [bat] | [bat]
    FiveHourBatteryOnly = 3 // [bat]
}

public sealed class QuotaBucket
{
    public string Id { get; init; } = string.Empty;
    public string Label { get; init; } = string.Empty;
    public BucketKind Kind { get; init; } = BucketKind.Other;
    public double? RemainingPercent { get; init; }
    public DateTimeOffset? ResetTimeUtc { get; init; }
    public string? ResetTextRaw { get; init; }

    public int? DisplayPercent => RemainingPercent.HasValue
        ? (int)Math.Clamp(Math.Round(RemainingPercent.Value, MidpointRounding.AwayFromZero), 0, 100)
        : null;

    public string RemainingText => DisplayPercent.HasValue
        ? $"剩余 {DisplayPercent.Value}%"
        : "剩余 --%";

    public string PillPercentText => DisplayPercent.HasValue
        ? $"{DisplayPercent.Value}%"
        : "--%";

    public string FormatResetCountdown(DateTimeOffset? nowUtc = null)
    {
        if (ResetTimeUtc.HasValue)
        {
            var now = nowUtc ?? DateTimeOffset.UtcNow;
            var diff = ResetTimeUtc.Value - now;
            if (diff <= TimeSpan.Zero)
                return "Resets soon";

            if (diff.TotalDays >= 1)
            {
                var days = (int)diff.TotalDays;
                var hours = diff.Hours;
                return hours > 0 ? $"Resets in {days}d {hours}h" : $"Resets in {days}d";
            }

            if (diff.TotalHours >= 1)
            {
                var hours = (int)diff.TotalHours;
                var minutes = diff.Minutes;
                return minutes > 0 ? $"Resets in {hours}h {minutes}m" : $"Resets in {hours}h";
            }

            var mins = Math.Max(1, (int)Math.Ceiling(diff.TotalMinutes));
            return $"Resets in {mins}m";
        }

        if (!string.IsNullOrWhiteSpace(ResetTextRaw))
        {
            var raw = ResetTextRaw.Trim();
            if (raw.StartsWith("Reset", StringComparison.OrdinalIgnoreCase))
                return raw;
            return $"Resets in {raw}";
        }

        return string.Empty;
    }
}

public sealed class QuotaModelGroup
{
    public string Id { get; init; } = string.Empty;
    public string DisplayName { get; init; } = string.Empty;
    public List<QuotaBucket> Buckets { get; init; } = new();

    public QuotaBucket? FiveHour => Buckets.FirstOrDefault(b => b.Kind == BucketKind.FiveHour);
    public QuotaBucket? Weekly => Buckets.FirstOrDefault(b => b.Kind == BucketKind.Weekly);

    public IEnumerable<QuotaBucket> OrderedBuckets =>
        Buckets.OrderBy(b => b.Kind switch
        {
            BucketKind.Weekly => 0,
            BucketKind.FiveHour => 1,
            _ => 2
        });
}

public sealed class QuotaSnapshot
{
    public bool Success { get; init; }
    public bool NeedsLogin { get; init; }
    public bool AgyMissing { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset FetchedAt { get; init; } = DateTimeOffset.Now;
    public List<QuotaModelGroup> Groups { get; init; } = new();

    public QuotaModelGroup? ResolveTrackedGroup(string? trackedGroupId)
    {
        if (Groups.Count == 0)
            return null;

        if (!string.IsNullOrWhiteSpace(trackedGroupId))
        {
            var exact = Groups.FirstOrDefault(g =>
                string.Equals(g.Id, trackedGroupId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(g.DisplayName, trackedGroupId, StringComparison.OrdinalIgnoreCase));
            if (exact != null)
                return exact;
        }

        var gemini = Groups.FirstOrDefault(g =>
            g.Id.Contains("gemini", StringComparison.OrdinalIgnoreCase) ||
            g.DisplayName.Contains("gemini", StringComparison.OrdinalIgnoreCase));
        return gemini ?? Groups[0];
    }

    public static QuotaSnapshot MissingAgy() => new()
    {
        Success = false,
        AgyMissing = true,
        ErrorMessage = "未检测到 agy CLI，请先安装或指定路径。",
        FetchedAt = DateTimeOffset.Now
    };

    public static QuotaSnapshot LoginRequired(string? detail = null) => new()
    {
        Success = false,
        NeedsLogin = true,
        ErrorMessage = string.IsNullOrWhiteSpace(detail)
            ? "未登录 agy CLI，点击下方按钮打开终端完成一次登录。"
            : detail,
        FetchedAt = DateTimeOffset.Now
    };

    public static QuotaSnapshot Failed(string message) => new()
    {
        Success = false,
        ErrorMessage = message,
        FetchedAt = DateTimeOffset.Now
    };
}

public sealed class AppConfig
{
    public const double DefaultOffsetFromRight = 156;
    public const double DefaultOffsetFromBottom = 39;

    public bool? UseAutoPosition { get; set; } = true;
    public double? OffsetFromRight { get; set; } = DefaultOffsetFromRight;
    public double OffsetFromBottom { get; set; } = DefaultOffsetFromBottom;
    public bool LockPosition { get; set; } = false;
    public bool ShowTrayIcon { get; set; } = false;
    public string Theme { get; set; } = "light";
    public string TrackedGroupId { get; set; } = string.Empty;
    public bool ShowShortLabels { get; set; } = false;
    public int PollIntervalSeconds { get; set; } = 60;
    public string? AgyPathOverride { get; set; }

    [JsonIgnore]
    public bool IsDark => string.Equals(Theme, "dark", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public bool EffectiveUseAutoPosition => UseAutoPosition ?? true;

    [JsonIgnore]
    public double EffectiveOffsetFromRight => OffsetFromRight ?? DefaultOffsetFromRight;

    public void ResetPosition()
    {
        UseAutoPosition = true;
        OffsetFromRight = DefaultOffsetFromRight;
        OffsetFromBottom = DefaultOffsetFromBottom;
    }
}

public static class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AntigravityQuotaBattery");

    public static string ConfigPath => Path.Combine(ConfigDirectory, "config.json");

    public static AppConfig Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var json = File.ReadAllText(ConfigPath);
                var cfg = JsonSerializer.Deserialize<AppConfig>(json, JsonOptions);
                if (cfg != null)
                {
                    if (!cfg.UseAutoPosition.HasValue)
                        cfg.UseAutoPosition = true;
                    if (!cfg.OffsetFromRight.HasValue)
                    {
                        cfg.OffsetFromRight = AppConfig.DefaultOffsetFromRight;
                        cfg.OffsetFromBottom = AppConfig.DefaultOffsetFromBottom;
                    }
                    cfg.PollIntervalSeconds = Math.Clamp(cfg.PollIntervalSeconds, 15, 600);
                    return cfg;
                }
            }
        }
        catch
        {
            // Fall back to defaults on corrupted config.
        }

        return new AppConfig();
    }

    public static void Save(AppConfig config)
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            var json = JsonSerializer.Serialize(config, JsonOptions);
            File.WriteAllText(ConfigPath, json);
        }
        catch
        {
            // Ignore transient IO failures.
        }
    }
}
