using System.Net;
using System.Text;
using Microsoft.Extensions.Logging;
using PhoneBox.Agent;
using Xunit;

/// <summary>Cursor's usage, read with the Cursor CLI's token. These tests never read the Keychain or call the network.</summary>
public sealed class CursorQuotaTests
{
    private const long Now = 1_796_400_000_000;
    private const string Usage = """
        {"billingCycleStart":"1796298150000","billingCycleEnd":"1798976550000",
         "planUsage":{"totalSpend":116655,"includedSpend":7000,"bonusSpend":109655,"limit":7000,"remainingBonus":false,
           "autoPercentUsed":80.74236111111112,"apiPercentUsed":14.036363636363635,"totalPercentUsed":79.4923339011925},
         "spendLimitUsage":{"individualLimit":2000,"individualRemaining":2000,"limitType":"user"},"enabled":true}
        """;

    private static string B64(string json) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(json)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string Jwt(long expSeconds) => "e30." + B64("{\"exp\":" + expSeconds + ",\"sub\":\"fixture|user\"}") + ".sig";

    [Fact]
    public void UsageGivesThreeLimitsWithResetAndWindow()
    {
        var r = CursorQuota.ParseUsage(Usage, "Pro+")!.Value;
        Assert.Equal("Pro+", r.Plan);
        Assert.Equal(["Total", "Auto", "API"], r.Limits.Select(l => l.Label));
        Assert.Equal(79.4923339011925, r.Limits[0].Percent, 6);
        Assert.Equal("normal", r.Limits[0].Severity);
        Assert.Equal("warning", r.Limits[1].Severity);
        Assert.Equal(14.036363636363635, r.Limits[2].Percent, 6);
        Assert.All(r.Limits, l => Assert.Equal(1798976550000, l.ResetsAt));
        Assert.All(r.Limits, l => Assert.Equal((1798976550000 - 1796298150000) / 1000, l.WindowSec));
        Assert.Equal("On-demand $0.00 / $20.00", r.Extra);
    }

    [Fact]
    public void CycleFieldsMayBeNumbersAndPlanDefaultsToCursor()
    {
        var r = CursorQuota.ParseUsage("""{"billingCycleStart":1000000,"billingCycleEnd":4600000,"planUsage":{"totalPercentUsed":120}}""", null)!.Value;
        Assert.Equal("Cursor", r.Plan);
        Assert.Equal(4_600_000, r.Limits[0].ResetsAt);
        Assert.Equal(3600, r.Limits[0].WindowSec);
        Assert.Equal(100, r.Limits[0].Percent);
        Assert.Equal("critical", r.Limits[0].Severity);
        Assert.Null(r.Extra);
    }

    [Fact]
    public void IncludedIsTheFallback()
    {
        var r = CursorQuota.ParseUsage("""{"planUsage":{"includedSpend":3500,"limit":7000}}""", null)!.Value;
        var l = Assert.Single(r.Limits);
        Assert.Equal("Included", l.Label);
        Assert.Equal(50, l.Percent);
        Assert.Null(l.ResetsAt);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"planUsage":{"limit":0,"includedSpend":5}}""")]
    public void AnUnrecognizedReplyIsNull(string json) => Assert.Null(CursorQuota.ParseUsage(json, null));

    [Fact]
    public void PlanNameIsRead()
    {
        Assert.Equal("Pro+", CursorQuota.ParsePlanName("""{"planInfo":{"planName":"Pro+"}}"""));
        Assert.Null(CursorQuota.ParsePlanName("""{"planInfo":{}}"""));
    }

    [Fact]
    public void TokenExpiryReadsTheJwtExp()
    {
        Assert.Equal(1_800_000_000_000, CursorQuota.TokenExpiry(Jwt(1_800_000_000)));
        Assert.Null(CursorQuota.TokenExpiry("not-a-jwt"));
        Assert.Null(CursorQuota.TokenExpiry("a." + B64("{\"sub\":\"x\"}") + ".c"));
        Assert.Null(CursorQuota.TokenExpiry("a.!!!.c"));
    }

    private static (QuotaMonitor Agent, Script Http) Agent(string token)
    {
        var http = new Script();
        return (new QuotaMonitor(new ListLog()) { CursorTokenSource = () => token, HttpHandler = http }, http);
    }

    [Fact]
    public async Task AGoodReplyShowsACursorCard()
    {
        var (agent, http) = Agent(Jwt(Now / 1000 + 3600));
        http.Reply = r => Ok(r.RequestUri!.AbsolutePath.EndsWith("GetPlanInfo") ? """{"planInfo":{"planName":"Pro+"}}""" : Usage);
        await agent.CursorTickAsync(Now, default);
        var card = Assert.Single(agent.Snapshot(Now), p => p.Id == "cursor");
        Assert.Equal("Cursor", card.Name);
        Assert.Equal("Pro+", card.Plan);
        Assert.Equal(3, card.Limits.Count);
        Assert.Null(card.Error);
        Assert.All(http.Hosts, h => Assert.Equal("api2.cursor.sh", h));
    }

    [Fact]
    public async Task AnExpiredTokenIsNeverSent()
    {
        var (agent, http) = Agent(Jwt(Now / 1000 - 10));
        await agent.CursorTickAsync(Now, default);
        Assert.Empty(http.Hosts);
        var card = Assert.Single(agent.Snapshot(Now), p => p.Id == "cursor");
        Assert.Equal(QuotaMonitor.CursorExpiredMessage, card.Error);
    }

    private static HttpResponseMessage Ok(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private sealed class Script : HttpMessageHandler
    {
        public List<string> Hosts { get; } = [];
        public Func<HttpRequestMessage, HttpResponseMessage> Reply { get; set; } = static _ => new HttpResponseMessage(HttpStatusCode.NotFound);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hosts.Add(request.RequestUri!.Host);
            return Task.FromResult(Reply(request));
        }
    }

    private sealed class ListLog : ILogger<QuotaMonitor>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) { }
    }
}
