using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;

namespace PhoneBox.Agent;

/// <summary>
/// Reads the e-mail of the account a quota card belongs to from the tool's own sign-in file (Claude Code .claude.json,
/// Codex auth.json id_token, Cursor cli-config.json). Only the e-mail is read and kept: no token or other field leaves
/// this class. Cached per file by last-write time, re-checked at most every 60 s.
/// </summary>
internal sealed class QuotaAccountEmails(string home)
{
    private enum Kind { Claude, Codex, Cursor }
    private sealed record Entry(long CheckedAt, DateTime Written, string? Email);

    private readonly ConcurrentDictionary<string, Entry> _cache = new();
    internal Func<long> Clock { get; init; } = () => Environment.TickCount64;
    private const long RecheckMs = 60_000;

    public string? For(string providerId, AgentConfig cfg)
    {
        try
        {
            var (kind, path) = Resolve(providerId, cfg);
            return path is null ? null : Read(kind, path);
        }
        catch { return null; }
    }

    private (Kind, string?) Resolve(string id, AgentConfig cfg)
    {
        var at = id.IndexOf('@');
        var name = at < 0 ? id : id[..at];
        var label = at < 0 ? null : id[(at + 1)..];
        switch (name)
        {
            case "claude":
                if (label is null) return (Kind.Claude, Path.Combine(home, ".claude.json"));
                var c = cfg.Claude.ExtraCredentialDirs?.FirstOrDefault(d => d?.Label == label);
                return (Kind.Claude, c is null ? null : Path.Combine(ExpandHome(c.Dir), ".claude.json"));
            case "codex":
                if (label is null) return (Kind.Codex, Path.Combine(home, ".codex", "auth.json"));
                var x = cfg.CodexBar.ExtraCodexHomes?.FirstOrDefault(d => d?.Label == label);
                return (Kind.Codex, x is null ? null : Path.Combine(ExpandHome(x.Dir), "auth.json"));
            case "cursor" when label is null:
                return (Kind.Cursor, Path.Combine(home, ".cursor", "cli-config.json"));
            default:
                return (Kind.Claude, null);
        }
    }

    private string ExpandHome(string dir) => dir.StartsWith('~') ? home + dir[1..] : dir;

    private string? Read(Kind kind, string path)
    {
        var now = Clock();
        if (_cache.TryGetValue(path, out var e) && now - e.CheckedAt < RecheckMs) return e.Email;
        string? email = null;
        var written = DateTime.MinValue;
        try
        {
            var fi = new FileInfo(path);
            if (fi.Exists)
            {
                written = fi.LastWriteTimeUtc;
                if (e is not null && e.Written == written) email = e.Email;
                else email = Parse(kind, File.ReadAllText(path));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or FormatException) { email = null; }
        _cache[path] = new Entry(now, written, email);
        return email;
    }

    private static string? Parse(Kind kind, string text)
    {
        using var doc = JsonDocument.Parse(text);
        var r = doc.RootElement;
        switch (kind)
        {
            case Kind.Claude: return Str(r, "oauthAccount", "emailAddress");
            case Kind.Cursor: return Str(r, "authInfo", "email");
            default:
            {
                var jwt = Str(r, "tokens", "id_token");
                var parts = jwt?.Split('.');
                if (parts is not { Length: >= 2 }) return null;
                var b = parts[1].Replace('-', '+').Replace('_', '/');
                b = b.PadRight(b.Length + (4 - b.Length % 4) % 4, '=');
                using var payload = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(b)));
                return Str(payload.RootElement, "email");
            }
        }
    }

    private static string? Str(JsonElement e, params string[] path)
    {
        foreach (var k in path)
        {
            if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(k, out e)) return null;
        }
        return e.ValueKind == JsonValueKind.String && e.GetString() is { Length: > 0 } s ? s : null;
    }
}
