using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AntigravityQuotaBattery.Models;

namespace AntigravityQuotaBattery.Services;

public static class AgyQuotaService
{
    private static readonly Regex PercentRegex = new(@"(\d+(?:\.\d+)?)\s*%", RegexOptions.Compiled);
    private static readonly Regex ResetRegex = new(@"(?:reset(?:s)?\s+(?:in\s+)?|in\s+)([0-9]+\s*[dhm](?:\s+[0-9]+\s*[dhm])*)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string? FindAgyExecutable(string? overridePath = null)
    {
        if (!string.IsNullOrWhiteSpace(overridePath) && File.Exists(overridePath))
            return overridePath;

        var candidates = new List<string>();

        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                candidates.Add(Path.Combine(dir, "agy.exe"));
                candidates.Add(Path.Combine(dir, "agy.cmd"));
            }
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

        candidates.Add(Path.Combine(localAppData, "agy", "bin", "agy.exe"));
        candidates.Add(Path.Combine(localAppData, "agy", "agy.exe"));
        candidates.Add(Path.Combine(localAppData, "Programs", "agy", "agy.exe"));
        candidates.Add(Path.Combine(userProfile, ".local", "bin", "agy.exe"));
        candidates.Add(Path.Combine(userProfile, ".agy", "bin", "agy.exe"));

        return candidates.FirstOrDefault(File.Exists);
    }

    public static async Task<QuotaSnapshot> FetchAsync(string? overridePath = null, CancellationToken ct = default)
    {
        var agyPath = FindAgyExecutable(overridePath);
        if (agyPath == null)
            return QuotaSnapshot.MissingAgy();

        try
        {
            var (exitCode, stdout, stderr) = await RunAgyAsync(agyPath, "usage --json", TimeSpan.FromSeconds(15), ct);
            var combined = $"{stdout}\n{stderr}";

            if (LooksLikeLoginRequired(combined))
                return QuotaSnapshot.LoginRequired();

            var parsed = ParseJsonOutput(stdout);
            if (parsed != null && parsed.Groups.Count > 0)
                return parsed;

            // Fallback: try plain text `agy usage` if JSON format wasn't recognized.
            var (textExit, textOut, textErr) = await RunAgyAsync(agyPath, "usage", TimeSpan.FromSeconds(15), ct);
            var textCombined = $"{textOut}\n{textErr}";
            if (LooksLikeLoginRequired(textCombined))
                return QuotaSnapshot.LoginRequired();

            var textParsed = ParseTextOutput(textOut);
            if (textParsed != null && textParsed.Groups.Count > 0)
                return textParsed;

            if (exitCode != 0 || textExit != 0)
            {
                var errSnippet = FirstNonEmptyLine(stderr, textErr, stdout, textOut) ?? $"exit code {exitCode}";
                return QuotaSnapshot.Failed($"agy 执行失败：{TrimForDisplay(errSnippet, 120)}");
            }

            return QuotaSnapshot.Failed("未识别到额度字段，请点击登录或升级 agy CLI。");
        }
        catch (OperationCanceledException)
        {
            return QuotaSnapshot.Failed("查询超时，请检查网络或重试。");
        }
        catch (Exception ex)
        {
            return QuotaSnapshot.Failed($"查询出错：{TrimForDisplay(ex.Message, 100)}");
        }
    }

    public static void LaunchAgyLoginTerminal(string? overridePath = null)
    {
        var agyPath = FindAgyExecutable(overridePath);
        var cmd = agyPath != null
            ? $"-NoExit -Command \"& '{agyPath.Replace("'", "''")}'\""
            : "-NoExit -Command \"irm https://antigravity.google/cli/install.ps1 | iex; agy\"";

        Process.Start(new ProcessStartInfo
        {
            FileName = "powershell.exe",
            Arguments = cmd,
            UseShellExecute = true
        });
    }

    public static QuotaSnapshot? ParseJsonOutput(string rawOutput)
    {
        if (string.IsNullOrWhiteSpace(rawOutput))
            return null;

        var jsonText = ExtractJsonPayload(rawOutput);
        if (jsonText == null)
            return null;

        try
        {
            using var doc = JsonDocument.Parse(jsonText);
            var root = doc.RootElement;

            var groups = new List<QuotaModelGroup>();

            // Schema 1: { command: { data: { groups: [...] } } }
            if (TryGetPropertyIgnoreCase(root, "command", out var cmd) &&
                TryGetPropertyIgnoreCase(cmd, "data", out var data))
            {
                ExtractGroupsFromElement(data, groups);
            }

            // Schema 2: { data: { groups: [...] } }
            if (groups.Count == 0 && TryGetPropertyIgnoreCase(root, "data", out var topData))
            {
                ExtractGroupsFromElement(topData, groups);
            }

            // Schema 3: root itself has groups / model_groups / quotas / models
            if (groups.Count == 0)
            {
                ExtractGroupsFromElement(root, groups);
            }

            if (groups.Count == 0)
                return null;

            return new QuotaSnapshot
            {
                Success = true,
                FetchedAt = DateTimeOffset.Now,
                Groups = groups
            };
        }
        catch
        {
            return null;
        }
    }

    public static QuotaSnapshot? ParseTextOutput(string rawText)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return null;

        var lines = rawText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var groups = new List<QuotaModelGroup>();
        QuotaModelGroup? current = null;

        foreach (var line in lines)
        {
            var pctMatch = PercentRegex.Match(line);
            if (!pctMatch.Success)
            {
                // Potential group header line
                if (line.Contains("Gemini", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Claude", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("GPT", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Models", StringComparison.OrdinalIgnoreCase))
                {
                    var name = NormalizeGroupName(line, line);
                    current = groups.FirstOrDefault(g => string.Equals(g.DisplayName, name, StringComparison.OrdinalIgnoreCase));
                    if (current == null)
                    {
                        current = new QuotaModelGroup { Id = line.Trim(), DisplayName = name };
                        groups.Add(current);
                    }
                }
                continue;
            }

            if (!double.TryParse(pctMatch.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct))
                continue;

            var kind = ClassifyBucket(line, line);
            if (kind == BucketKind.Other && !line.Contains("limit", StringComparison.OrdinalIgnoreCase))
                continue;

            // Check if the line itself mentions a group name
            var lineGroup = current;
            if (line.Contains("Gemini", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Claude", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("GPT", StringComparison.OrdinalIgnoreCase))
            {
                var inferred = line.Contains("Gemini", StringComparison.OrdinalIgnoreCase)
                    ? "Gemini Models"
                    : "Claude and GPT models";
                lineGroup = groups.FirstOrDefault(g => string.Equals(g.DisplayName, inferred, StringComparison.OrdinalIgnoreCase));
                if (lineGroup == null)
                {
                    lineGroup = new QuotaModelGroup { Id = inferred, DisplayName = inferred };
                    groups.Add(lineGroup);
                }
            }

            if (lineGroup == null)
            {
                lineGroup = new QuotaModelGroup { Id = "default", DisplayName = "Models" };
                groups.Add(lineGroup);
                current = lineGroup;
            }

            var resetMatch = ResetRegex.Match(line);
            var rawReset = resetMatch.Success ? $"Resets in {resetMatch.Groups[1].Value}" : null;

            lineGroup.Buckets.Add(new QuotaBucket
            {
                Id = kind == BucketKind.FiveHour ? "5h" : kind == BucketKind.Weekly ? "weekly" : line,
                Label = FormatBucketLabel(kind, null),
                Kind = kind,
                RemainingPercent = Math.Clamp(pct, 0, 100),
                ResetTextRaw = rawReset
            });
        }

        groups.RemoveAll(g => g.Buckets.Count == 0);
        if (groups.Count == 0)
            return null;

        return new QuotaSnapshot
        {
            Success = true,
            FetchedAt = DateTimeOffset.Now,
            Groups = groups
        };
    }

    private static void ExtractGroupsFromElement(JsonElement container, List<QuotaModelGroup> groups)
    {
        if (container.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in container.EnumerateArray())
            {
                var g = ParseGroupObject(item);
                if (g != null && g.Buckets.Count > 0)
                    groups.Add(g);
            }
            return;
        }

        if (container.ValueKind != JsonValueKind.Object)
            return;

        foreach (var propName in new[] { "groups", "model_groups", "modelGroups", "quotas", "pools" })
        {
            if (TryGetPropertyIgnoreCase(container, propName, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var g = ParseGroupObject(item);
                    if (g != null && g.Buckets.Count > 0)
                        groups.Add(g);
                }
                if (groups.Count > 0)
                    return;
            }
        }

        // Fallback: root object directly holds `buckets`
        if (TryGetPropertyIgnoreCase(container, "buckets", out var rootBuckets) && rootBuckets.ValueKind == JsonValueKind.Array)
        {
            var g = new QuotaModelGroup { Id = "default", DisplayName = "Models" };
            foreach (var b in rootBuckets.EnumerateArray())
            {
                var bucket = ParseBucketObject(b);
                if (bucket != null)
                    g.Buckets.Add(bucket);
            }
            if (g.Buckets.Count > 0)
                groups.Add(g);
        }
    }

    private static QuotaModelGroup? ParseGroupObject(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
            return null;

        var id = GetString(el, "id") ?? GetString(el, "name") ?? GetString(el, "group") ?? "models";
        var rawName = GetString(el, "display_name")
                      ?? GetString(el, "displayName")
                      ?? GetString(el, "label")
                      ?? GetString(el, "title")
                      ?? GetString(el, "name")
                      ?? GetString(el, "description")
                      ?? id;

        var buckets = new List<QuotaBucket>();

        foreach (var key in new[] { "buckets", "limits", "windows", "quotas" })
        {
            if (TryGetPropertyIgnoreCase(el, key, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var bucket = ParseBucketObject(item);
                    if (bucket != null)
                        buckets.Add(bucket);
                }
                if (buckets.Count > 0)
                    break;
            }
        }

        if (buckets.Count == 0)
            return null;

        return new QuotaModelGroup
        {
            Id = id,
            DisplayName = NormalizeGroupName(id, rawName),
            Buckets = buckets
        };
    }

    private static QuotaBucket? ParseBucketObject(JsonElement el)
    {
        if (el.ValueKind != JsonValueKind.Object)
            return null;

        var id = GetString(el, "id") ?? GetString(el, "window") ?? GetString(el, "type") ?? GetString(el, "limit_type") ?? "";
        var rawLabel = GetString(el, "label") ?? GetString(el, "display_name") ?? GetString(el, "displayName") ?? GetString(el, "name") ?? "";
        var kind = ClassifyBucket(id, rawLabel);

        double? remainingPct = null;

        if (TryGetDouble(el, "remaining_fraction", out var frac) || TryGetDouble(el, "remainingFraction", out frac))
        {
            remainingPct = frac <= 1.0 ? frac * 100.0 : frac;
        }
        else if (TryGetDouble(el, "remaining_percent", out var pct) ||
                 TryGetDouble(el, "remainingPercent", out pct) ||
                 TryGetDouble(el, "remaining_percentage", out pct) ||
                 TryGetDouble(el, "percent_remaining", out pct))
        {
            remainingPct = pct;
        }
        else if (TryGetDouble(el, "used_fraction", out var usedFrac) || TryGetDouble(el, "usedFraction", out usedFrac))
        {
            var uf = usedFrac <= 1.0 ? usedFrac * 100.0 : usedFrac;
            remainingPct = 100.0 - uf;
        }
        else if (TryGetDouble(el, "used_percent", out var usedPct) || TryGetDouble(el, "usedPercent", out usedPct))
        {
            remainingPct = 100.0 - usedPct;
        }

        if (remainingPct.HasValue)
            remainingPct = Math.Clamp(remainingPct.Value, 0, 100);

        DateTimeOffset? resetUtc = null;
        var resetStr = GetString(el, "reset_time")
                       ?? GetString(el, "resetTime")
                       ?? GetString(el, "resets_at")
                       ?? GetString(el, "resetsAt");
        if (!string.IsNullOrWhiteSpace(resetStr) && DateTimeOffset.TryParse(resetStr, out var parsedDt))
            resetUtc = parsedDt.ToUniversalTime();

        var resetTextRaw = GetString(el, "resets_in")
                           ?? GetString(el, "resetsIn")
                           ?? GetString(el, "reset_in")
                           ?? GetString(el, "resetIn");

        return new QuotaBucket
        {
            Id = string.IsNullOrWhiteSpace(id) ? kind.ToString().ToLowerInvariant() : id,
            Label = FormatBucketLabel(kind, rawLabel),
            Kind = kind,
            RemainingPercent = remainingPct,
            ResetTimeUtc = resetUtc,
            ResetTextRaw = resetTextRaw
        };
    }

    private static string NormalizeGroupName(string id, string rawName)
    {
        var probe = $"{id} {rawName}";
        if (probe.Contains("gemini", StringComparison.OrdinalIgnoreCase))
            return "Gemini Models";
        if (probe.Contains("claude", StringComparison.OrdinalIgnoreCase) || probe.Contains("gpt", StringComparison.OrdinalIgnoreCase) || probe.Contains("third", StringComparison.OrdinalIgnoreCase) || probe.Contains("3p", StringComparison.OrdinalIgnoreCase))
            return "Claude and GPT models";

        var cleaned = Regex.Replace(rawName, @"\s*\([^)]*\)\s*", " ").Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? id : cleaned;
    }

    private static BucketKind ClassifyBucket(string id, string label)
    {
        var probe = $"{id} {label}".ToLowerInvariant();
        if (probe.Contains("5h") || probe.Contains("5-hour") || probe.Contains("5 hour") || probe.Contains("five_hour") || probe.Contains("sliding"))
            return BucketKind.FiveHour;
        if (probe.Contains("week") || probe.Contains("7d") || probe.Contains("rolling_cycle") || probe.Contains("weekly"))
            return BucketKind.Weekly;
        return BucketKind.Other;
    }

    private static string FormatBucketLabel(BucketKind kind, string? rawLabel) => kind switch
    {
        BucketKind.Weekly => "Weekly limit",
        BucketKind.FiveHour => "5h limit",
        _ => string.IsNullOrWhiteSpace(rawLabel) ? "Quota limit" : rawLabel.Trim()
    };

    private static bool LooksLikeLoginRequired(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return false;

        return text.Contains("not authenticated", StringComparison.OrdinalIgnoreCase)
               || text.Contains("sign in", StringComparison.OrdinalIgnoreCase)
               || text.Contains("log in", StringComparison.OrdinalIgnoreCase)
               || text.Contains("please login", StringComparison.OrdinalIgnoreCase)
               || text.Contains("unauthorized", StringComparison.OrdinalIgnoreCase)
               || text.Contains("no credentials", StringComparison.OrdinalIgnoreCase)
               || text.Contains("authentication required", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunAgyAsync(
        string agyPath,
        string arguments,
        TimeSpan timeout,
        CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = agyPath,
            Arguments = arguments,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 agy 进程。");
        proc.StandardInput.Close();

        var stdoutTask = proc.StandardOutput.ReadToEndAsync(ct);
        var stderrTask = proc.StandardError.ReadToEndAsync(ct);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(timeout);

        try
        {
            await proc.WaitForExitAsync(timeoutCts.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }

        return (proc.ExitCode, await stdoutTask, await stderrTask);
    }

    private static string? ExtractJsonPayload(string raw)
    {
        var trimmed = raw.Trim();
        if ((trimmed.StartsWith('{') && trimmed.EndsWith('}')) ||
            (trimmed.StartsWith('[') && trimmed.EndsWith(']')))
        {
            return trimmed;
        }

        var firstBrace = trimmed.IndexOf('{');
        var lastBrace = trimmed.LastIndexOf('}');
        if (firstBrace >= 0 && lastBrace > firstBrace)
            return trimmed.Substring(firstBrace, lastBrace - firstBrace + 1);

        return null;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        if (obj.ValueKind == JsonValueKind.Object)
        {
            if (obj.TryGetProperty(name, out value))
                return true;

            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
        }

        value = default;
        return false;
    }

    private static string? GetString(JsonElement obj, string name)
    {
        if (TryGetPropertyIgnoreCase(obj, name, out var el) && el.ValueKind == JsonValueKind.String)
            return el.GetString();
        return null;
    }

    private static bool TryGetDouble(JsonElement obj, string name, out double value)
    {
        if (TryGetPropertyIgnoreCase(obj, name, out var el))
        {
            if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value))
                return true;
            if (el.ValueKind == JsonValueKind.String && double.TryParse(el.GetString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value))
                return true;
        }
        value = 0;
        return false;
    }

    private static string? FirstNonEmptyLine(params string[] sources)
    {
        foreach (var src in sources)
        {
            if (string.IsNullOrWhiteSpace(src))
                continue;
            var line = src.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault();
            if (!string.IsNullOrWhiteSpace(line))
                return line;
        }
        return null;
    }

    private static string TrimForDisplay(string text, int maxLen) =>
        text.Length <= maxLen ? text : text[..maxLen] + "...";
}
