using System.Globalization;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Reads the Cursor account's usage from the Cursor dashboard API, with the access token the Cursor CLI keeps in the
/// macOS login Keychain. The token is only read here: nothing in this type stores it, logs it, or puts it (or its
/// claims) on a <see cref="QuotaProvider"/>.
/// </summary>
internal static class CursorQuota
{
    internal const string ApiBase = "https://api2.cursor.sh";
    internal const string UsagePath = "/aiserver.v1.DashboardService/GetCurrentPeriodUsage";
    internal const string PlanPath = "/aiserver.v1.DashboardService/GetPlanInfo";
    internal const string KeychainService = "cursor-access-token";

    /// <summary>One reading: the limits, the line under the card and the card's subtitle.</summary>
    internal readonly record struct Reading(string Plan, IReadOnlyList<QuotaLimit> Limits, string? Extra);

    /// <summary>The JWT's <c>exp</c> in Unix ms; null when the text is not a JWT or has no usable exp.</summary>
    internal static long? TokenExpiry(string token)
    {
        var parts = token.Trim().Split('.');
        if (parts.Length != 3) return null;
        try
        {
            var payload = parts[1].Replace('-', '+').Replace('_', '/');
            payload = payload.PadRight(payload.Length + (4 - payload.Length % 4) % 4, '=');
            using var doc = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("exp", out var exp)
                || exp.ValueKind != JsonValueKind.Number || !exp.TryGetDouble(out var seconds)
                || !double.IsFinite(seconds) || seconds is <= 0 or > long.MaxValue / 1000) return null;
            // a fractional exp (1.8e9) is still an expiry: an unknown one would let an expired token go out
            return (long)Math.Floor(seconds) * 1000;
        }
        catch (Exception ex) when (ex is FormatException or JsonException) { return null; }
    }

    internal static string? ParsePlanName(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var name = Prop(Prop(doc.RootElement, "planInfo"), "planName");
            return name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString())
                ? name.GetString()!.Trim() : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The usage reply, or null when it holds nothing this version recognizes.</summary>
    internal static Reading? ParseUsage(string json, string? plan)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(json); }
        catch (JsonException) { return null; }
        using (doc)
        {
            var root = doc.RootElement;
            var start = Millis(Prop(root, "billingCycleStart"));
            var end = Millis(Prop(root, "billingCycleEnd"));
            long? window = start is { } s && end is { } e && e > s ? (e - s) / 1000 : null;
            var used = Prop(root, "planUsage");
            var limits = new List<QuotaLimit>();
            foreach (var (label, field) in new[] { ("Total", "totalPercentUsed"), ("Auto", "autoPercentUsed"), ("API", "apiPercentUsed") })
                if (Finite(Prop(used, field)) is { } percent) limits.Add(Limit(label, percent, end, window));
            if (limits.Count == 0 && Finite(Prop(used, "includedSpend")) is { } included
                && Finite(Prop(used, "limit")) is > 0 and var cap)
                limits.Add(Limit("Included", included / cap * 100, end, window));
            if (limits.Count == 0) return null;

            string? extra = null;
            var spend = Prop(root, "spendLimitUsage");
            if (Finite(Prop(spend, "individualLimit")) is > 0 and var max)
            {
                var spent = max - (Finite(Prop(spend, "individualRemaining")) ?? max);
                extra = "On-demand " + Dollars(spent) + " / " + Dollars(max);
            }
            return new Reading(string.IsNullOrWhiteSpace(plan) ? "Cursor" : plan, limits, extra);
        }
    }

    private static string Dollars(double cents) =>
        "$" + (cents / 100).ToString("0.00", CultureInfo.InvariantCulture);

    private static QuotaLimit Limit(string label, double percent, long? resetsAt, long? windowSec)
    {
        var p = Math.Clamp(percent, 0, 100);
        return new QuotaLimit(label, p, resetsAt, windowSec, p >= 95 ? "critical" : p >= 80 ? "warning" : "normal");
    }

    /// <summary>int64 fields come as JSON strings; accept a string or a number.</summary>
    private static long? Millis(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String when long.TryParse(v.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) => n,
        JsonValueKind.Number when v.TryGetInt64(out var n) => n,
        _ => null,
    };

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static double? Finite(JsonElement v) =>
        v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var n) && double.IsFinite(n) ? n : null;
}
