using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace PhoneBox.Agent.Tests;

public sealed class QuotaAccountEmailsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pb-acct-").FullName;
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static string Jwt(string email)
    {
        static string B(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return B("{\"alg\":\"none\"}") + "." + B("{\"email\":\"" + email + "\",\"sub\":\"x\"}") + ".sig";
    }

    private string Write(string rel, string text)
    {
        var p = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(p)!);
        File.WriteAllText(p, text);
        return p;
    }

    private (QuotaAccountEmails, AgentConfig) Setup()
    {
        Write(".claude.json", """{"oauthAccount":{"emailAddress":"def@example.test"},"x":1}""");
        Write("cl2/.claude.json", """{"oauthAccount":{"emailAddress":"two@example.test"}}""");
        Write(".codex/auth.json", "{\"tokens\":{\"id_token\":\"" + Jwt("cx@example.test") + "\",\"access_token\":\"secret\"}}");
        Write("cx2/auth.json", "{\"tokens\":{\"id_token\":\"" + Jwt("cx2@example.test") + "\"}}");
        Write(".cursor/cli-config.json", """{"authInfo":{"email":"cur@example.test"}}""");
        var cfg = new AgentConfig();
        cfg.Claude.ExtraCredentialDirs = [new ClaudeCredentialDir { Label = "work", Dir = Path.Combine(_root, "cl2") }];
        cfg.CodexBar.ExtraCodexHomes = [new ClaudeCredentialDir { Label = "alt", Dir = "~/cx2" }];
        return (new QuotaAccountEmails(_root), cfg);
    }

    [Fact]
    public void ReadsEachToolsEmail()
    {
        var (e, cfg) = Setup();
        Assert.Equal("def@example.test", e.For("claude", cfg));
        Assert.Equal("two@example.test", e.For("claude@work", cfg));
        Assert.Equal("cx@example.test", e.For("codex", cfg));
        Assert.Equal("cx2@example.test", e.For("codex@alt", cfg));
        Assert.Equal("cur@example.test", e.For("cursor", cfg));
        Assert.Null(e.For("grok", cfg));
        Assert.Null(e.For("claude@nope", cfg));
    }

    [Fact]
    public void MissingOrBrokenFileGivesNull()
    {
        var (e, cfg) = Setup();
        File.Delete(Path.Combine(_root, ".cursor/cli-config.json"));
        Assert.Null(e.For("cursor", cfg));
        Write(".claude.json", "{ not json");
        Assert.Null(e.For("claude", cfg));
        Write(".codex/auth.json", """{"tokens":{"id_token":"a.!!!.c"}}""");
        Assert.Null(e.For("codex", cfg));
    }

    [Fact]
    public void SnapshotCarriesAccountOnlyWhenSettingIsOn()
    {
        var (e, _) = Setup();
        var path = Path.Combine(_root, "config.json");
        File.WriteAllText(path, "{}");
        var store = new ConfigStore(path);
        store.Get().CodexBar.ExtraCodexHomes = [new ClaudeCredentialDir { Label = "alt", Dir = "~/cx2" }];
        store.Get().Claude.ExtraCredentialDirs = [new ClaudeCredentialDir { Label = "work", Dir = Path.Combine(_root, "cl2") }];
        var mon = new QuotaMonitor(store, NullLogger<QuotaMonitor>.Instance) { AccountEmails = e };
        QuotaProvider P(string id) => new(id, id, "Pro", [], null, 1000, null);
        mon.SetStateForTest(claude: P("claude"), external: [P("codex"), P("cursor"), P("claude@work"), P("codex@alt")]);
        Assert.All(mon.Snapshot(1000), p => Assert.Null(p.Account));

        store.Get().CodexBar.ShowAccountEmail = true;
        var snap = mon.Snapshot(1000).ToDictionary(p => p.Id, p => p.Account);
        Assert.Equal("def@example.test", snap["claude"]);
        Assert.Equal("cx@example.test", snap["codex"]);
        Assert.Equal("cur@example.test", snap["cursor"]);
        Assert.Equal("two@example.test", snap["claude@work"]);
        Assert.Equal("cx2@example.test", snap["codex@alt"]);
    }
}
