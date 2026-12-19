using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

public sealed partial class QuotaMonitor
{
    /// <summary>Where the Cursor CLI's access token comes from (read only). Null: the macOS Keychain. Tests inject their own.</summary>
    internal Func<string?>? CursorTokenSource { get; init; }

    private volatile QuotaProvider? _cursor;
    /// <summary>The card while no page shows Cursor: put back when one does again before the next check is due.</summary>
    private QuotaProvider? _cursorParked;
    private long _cursorNextAt;
    private int _cursorFailures;
    private string? _cursorRefused;
    private long _cursorRefusedAt;
    private string? _cursorPlan;
    private long _cursorPlanAt;
    private long _cursorPlanRetryAt;

    internal const long CursorHealthyMs = 300_000;
    private const long CursorTokenRecheckMs = 60_000;
    private const long CursorRefusedRetryMs = 1_800_000;
    private const long CursorMaxWaitMs = 3_605_000;
    internal const long CursorPlanCacheMs = 6 * 3_600_000;
    private const string CursorName = "Cursor";
    internal const string CursorNoLoginMessage = "Not signed in to the Cursor CLI on this computer";
    internal const string CursorExpiredMessage = "The Cursor sign-in has expired; it refreshes when the Cursor CLI runs";
    private const string CursorRefusedMessage = "Cursor did not accept the sign-in; it will refresh when the Cursor CLI runs";

    /// <summary>Cursor is polled only while an enabled page shows Cursor quotas. Unit tests without a config poll it.</summary>
    internal bool IsCursorEnabled() => config is null || config.Get().ShowCursorQuota();

    private string? ReadCursorToken()
    {
        if (CursorTokenSource is not null) return CursorTokenSource();
#if !WINDOWS
        if (OperatingSystem.IsMacOS())
            return Sh.Run("/usr/bin/security", "find-generic-password", "-a", "cursor-user", "-s", CursorQuota.KeychainService, "-w")?.Trim();
#endif
        // shortcut: macOS Keychain only; Linux/Windows token locations of the Cursor CLI are not read, add them when someone needs them
        return null;
    }

    /// <summary>
    /// One pass of the usage loop for Cursor. The bearer of the Cursor CLI sign-in goes to api2.cursor.sh and nowhere
    /// else. It is not refreshed, not written anywhere and not put in the quota snapshot.
    /// </summary>
    internal async Task CursorTickAsync(long nowMs, CancellationToken ct)
    {
        var started = Environment.TickCount64;
        if (!IsCursorEnabled())
        {
            if (_cursor is { } shown) _cursorParked = shown;
            _cursor = null;
            return;
        }
        if (_cursorNextAt - nowMs > CursorMaxWaitMs) _cursorNextAt = nowMs + CursorMaxWaitMs;
        if (_cursorParked is { } parked) _cursor ??= parked;
        _cursorParked = null;
        if (nowMs < _cursorNextAt) return;

        var token = ReadCursorToken();
        if (string.IsNullOrWhiteSpace(token))
        {
            _cursor = KeepCursor(CursorNoLoginMessage);
            _cursorNextAt = nowMs + CursorTokenRecheckMs;
            return;
        }
        token = token.Trim();
        // The Cursor CLI refreshes its own token; an expired one is waited out here, never sent.
        // a minute of margin: a token that expires on the way earns a refusal and a 30-minute wait
        if (CursorQuota.TokenExpiry(token) is { } expires && expires <= nowMs + 60_000)
        {
            _cursor = KeepCursor(CursorExpiredMessage);
            _cursorNextAt = nowMs + CursorTokenRecheckMs;
            return;
        }
        var print = Fingerprint(token);
        if (print == _cursorRefused && nowMs - _cursorRefusedAt is >= 0 and < CursorRefusedRetryMs)
        {
            _cursor = KeepCursor(CursorRefusedMessage);
            _cursorNextAt = nowMs + CursorTokenRecheckMs;
            return;
        }

        var (ok, refused, retryAfter, failed) = await FetchCursor(token, nowMs, ct);
        var answeredMs = nowMs + Math.Max(0, Environment.TickCount64 - started);
        if (ok) { _cursorFailures = 0; _cursorNextAt = nowMs + CursorHealthyMs; }
        else if (refused) { _cursorRefused = print; _cursorRefusedAt = nowMs; _cursorNextAt = nowMs + CursorTokenRecheckMs; }
        else if (retryAfter is { } wait)
        {
            // at least a minute: Retry-After 0 (or a past date) must not turn every loop pass into a request
            _cursorNextAt = answeredMs + (long)Math.Clamp(wait.TotalMilliseconds, 60_000, 3_600_000);
            _cursor = KeepCursor("Cursor is limiting quota checks; trying again at "
                + DateTimeOffset.FromUnixTimeMilliseconds(_cursorNextAt).ToLocalTime().ToString("HH:mm"));
        }
        else if (failed) _cursorNextAt = nowMs + CursorBackoffMs(++_cursorFailures);
        else _cursorNextAt = nowMs + CursorBackoffMs(++_cursorFailures); // unrecognized reply
    }

    private async Task<(bool Ok, bool Refused, TimeSpan? RetryAfter, bool Failed)> FetchCursor(string token, long nowMs, CancellationToken ct)
    {
        try
        {
            using var req = CursorRequest(CursorQuota.UsagePath, token);
            using var res = await Http.SendAsync(req, ct);
            if (res.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable)
                return (false, false, RetryAfter(res.Headers.RetryAfter) ?? TimeSpan.FromMinutes(5), false);
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                _cursor = KeepCursor(CursorRefusedMessage);
                return (false, true, null, false);
            }
            if (!res.IsSuccessStatusCode)
            {
                log.LogDebug("cursor quota: HTTP {Status}", (int)res.StatusCode);
                _cursor = KeepCursor($"Could not fetch quota (HTTP {(int)res.StatusCode})");
                return (false, false, null, true);
            }
            var body = await res.Content.ReadAsStringAsync(ct);
            // the plan is asked only for a reply that holds usage
            if (CursorQuota.ParseUsage(body, null) is null)
            {
                log.LogDebug("cursor quota: unrecognized reply");
                _cursor = KeepCursor("Cursor sent a quota reply this version doesn't recognize");
                return (false, false, null, false);
            }
            var plan = await CursorPlan(token, nowMs, ct);
            var reading = CursorQuota.ParseUsage(body, plan)!.Value;
            _cursor = new QuotaProvider("cursor", CursorName, reading.Plan, reading.Limits, reading.Extra, nowMs, null);
            return (true, false, null, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            log.LogDebug("cursor quota: {Msg}", ex.Message);
            _cursor = KeepCursor("Could not fetch quota: " + ex.Message);
            return (false, false, null, true);
        }
    }

    /// <summary>The plan name, kept for 6 hours; optional, so a failed lookup is retried after 30 minutes and never fails the reading.</summary>
    private async Task<string?> CursorPlan(string token, long nowMs, CancellationToken ct)
    {
        if (_cursorPlan is { } cached && nowMs - _cursorPlanAt is >= 0 and < CursorPlanCacheMs) return cached;
        if (nowMs < _cursorPlanRetryAt && _cursorPlanRetryAt - nowMs <= 1_800_000) return _cursorPlan;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var req = CursorRequest(CursorQuota.PlanPath, token);
            using var res = await Http.SendAsync(req, budget.Token);
            if (res.IsSuccessStatusCode
                && CursorQuota.ParsePlanName(await res.Content.ReadAsStringAsync(budget.Token)) is { } plan)
            {
                _cursorPlan = plan;
                _cursorPlanAt = nowMs;
                _cursorPlanRetryAt = 0;
                return plan;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException)
        {
            log.LogDebug("cursor plan: {Msg}", ex.Message);
        }
        _cursorPlanRetryAt = nowMs + 1_800_000;
        return _cursorPlan;
    }

    private static HttpRequestMessage CursorRequest(string path, string token)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, CursorQuota.ApiBase + path)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Add("Connect-Protocol-Version", "1");
        return req;
    }

    private static long CursorBackoffMs(int failures) =>
        (long)TimeSpan.FromMinutes(Math.Min(15, Math.Pow(2, Math.Clamp(failures, 1, 10) - 1))).TotalMilliseconds;

    /// <summary>The last good reading stays on the card with the error beside it; with none, a card with only the error.</summary>
    private QuotaProvider KeepCursor(string error) =>
        _cursor is { UpdatedAt: not null } prev ? prev with { Error = error }
            : new QuotaProvider("cursor", CursorName, CursorName, [], null, null, error);
}
