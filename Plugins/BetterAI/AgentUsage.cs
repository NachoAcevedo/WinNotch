using System.Text.Json;

namespace WinNotch.Services;

public sealed record AgentUsageWindow(double UsedPercent, DateTimeOffset? ResetsAt, int? WindowMinutes, string? Label = null)
{
    public bool Expired(DateTimeOffset now) => ResetsAt is { } reset && reset <= now;
}

public sealed record AgentUsageSnapshot(DateTimeOffset ReportedAt, AgentUsageWindow? Short, AgentUsageWindow? Week);

/// <summary>Only provider-reported quotas: token totals are never converted into a guessed allowance.</summary>
public static class AgentUsageParser
{
    public static AgentUsageSnapshot? Parse(string json, DateTimeOffset fallbackTime)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var payload = root.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object ? p : root;
            if (!payload.TryGetProperty("rate_limits", out var limits) || limits.ValueKind != JsonValueKind.Object) return null;
            var at = root.TryGetProperty("timestamp", out var timestamp) && timestamp.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(timestamp.GetString(), out var parsedTime) ? parsedTime : fallbackTime;
            AgentUsageWindow? shortWindow = null, week = null;
            foreach (var name in new[] { "primary", "secondary", "five_hour", "seven_day" })
            {
                if (!limits.TryGetProperty(name, out var window) || window.ValueKind != JsonValueKind.Object) continue;
                var used = window.TryGetProperty("used_percent", out var percent) ? percent :
                    window.TryGetProperty("used_percentage", out percent) ? percent : default;
                if (used.ValueKind != JsonValueKind.Number || !used.TryGetDouble(out var value)
                    || !double.IsFinite(value) || value < 0 || value > 100) continue;
                int? minutes = window.TryGetProperty("window_minutes", out var duration)
                    && duration.ValueKind == JsonValueKind.Number && duration.TryGetInt32(out var m) && m > 0 ? m : null;
                minutes ??= name switch { "five_hour" => 300, "seven_day" => 10080, _ => null };
                DateTimeOffset? resets = null;
                if (window.TryGetProperty("resets_at", out var reset))
                {
                    if (reset.ValueKind == JsonValueKind.Number && reset.TryGetInt64(out var seconds))
                    {
                        try { resets = DateTimeOffset.FromUnixTimeSeconds(seconds); }
                        catch (ArgumentOutOfRangeException) { continue; }
                    }
                    else if (reset.ValueKind == JsonValueKind.String && DateTimeOffset.TryParse(reset.GetString(), out var date)) resets = date;
                }
                bool weekly = name == "seven_day" || (minutes > 1440) || (minutes == null && name == "secondary");
                var result = new AgentUsageWindow(value, resets, minutes, minutes == null ? name == "secondary" ? "Secundaria" : "Principal" : null);
                if (weekly) week = result; else shortWindow = result;
            }
            return shortWindow == null && week == null ? null : new(at, shortWindow, week);
        }
        catch (JsonException) { return null; }
    }
}
