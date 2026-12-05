using UsageDeck.Core.Providers;
using UsageDeck.Infrastructure.Providers.Antigravity;

namespace UsageDeck.Infrastructure.Tests;

public sealed class AntigravityUsageParserTests
{
    // Shape of `agy usage --json` from Antigravity CLI 1.5.18, with account details left out.
    internal const string UsageJson = """
        {"conversation_id":"","status":"SUCCESS","response":"Gemini Models\tWeekly Limit Remaining\t41%\t2026-12-08T23:58:19Z\n","duration_seconds":0,"num_turns":0,
         "usage":{"input_tokens":0,"output_tokens":0,"thinking_tokens":0,"cache_read_tokens":0,"total_tokens":0},
         "command":{"name":"usage","data":{"description":"Within each group, models share a weekly limit and a 5-hour limit.","groups":[
           {"name":"Gemini Models","description":"Models within this group: Gemini 4 Neon","buckets":[
             {"id":"gemini-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":0.40794599056243896,"reset_time":"2026-12-08T23:58:19Z"},
             {"id":"gemini-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":1,"reset_time":"2026-12-05T18:34:14Z"}]},
           {"name":"Claude and GPT models","description":"Models within this group: Claude Opus 5.5","buckets":[
             {"id":"3p-weekly","name":"Weekly Limit Remaining","window":"weekly","remaining_fraction":0.75,"reset_time":"1970-01-01T00:00:00Z"},
             {"id":"3p-5h","name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":1,"reset_time":"1970-01-01T00:00:00Z"}]}]}}}
        """;

    [Fact]
    public void ParseReadsEachGroupsWeeklyAndSessionLimits()
    {
        IReadOnlyList<UsageWindow> windows = AntigravityUsageParser.Parse(UsageJson);

        Assert.Equal(
            ["gemini-weekly", "gemini-session", "claude-gpt-weekly", "claude-gpt-session"],
            windows.Select(window => window.Id));
        Assert.Equal(
            ["Gemini weekly", "Gemini session", "Claude + GPT weekly", "Claude + GPT session"],
            windows.Select(window => window.DisplayName));

        UsageWindow geminiWeekly = windows[0];
        Assert.Equal(59.2, geminiWeekly.UsedPercent, precision: 1);
        Assert.Equal(new DateTimeOffset(2026, 12, 8, 23, 58, 19, TimeSpan.Zero), geminiWeekly.ResetsAt);
        Assert.Equal(TimeSpan.FromDays(7), geminiWeekly.Duration);
        Assert.Equal(UsageConfidence.Authoritative, geminiWeekly.Confidence);

        UsageWindow geminiSession = windows[1];
        Assert.Equal(0, geminiSession.UsedPercent);
        Assert.Equal(TimeSpan.FromHours(5), geminiSession.Duration);
    }

    [Fact]
    public void ParseTreatsTheUnixEpochAsNoResetTime()
    {
        // agy reports the epoch for a bucket whose window has not started.
        IReadOnlyList<UsageWindow> windows = AntigravityUsageParser.Parse(UsageJson);

        UsageWindow claudeWeekly = Assert.Single(windows, window => window.Id == "claude-gpt-weekly");
        Assert.Equal(25, claudeWeekly.UsedPercent);
        Assert.Null(claudeWeekly.ResetsAt);
    }

    [Fact]
    public void ParseNamesUnknownGroupsAndWindowsFromAgy()
    {
        const string json = """
            {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
              {"name":"Muse Models","buckets":[{"name":"Daily Limit Remaining","window":"1d","remaining_fraction":0.5}]}]}}}
            """;

        UsageWindow window = Assert.Single(AntigravityUsageParser.Parse(json));

        Assert.Equal("muse-daily-limit-remaining", window.Id);
        Assert.Equal("Muse Daily Limit Remaining", window.DisplayName);
        Assert.Equal(50, window.UsedPercent);
        Assert.Null(window.Duration);
    }

    [Fact]
    public void ParseSkipsBucketsWithoutAFraction()
    {
        const string json = """
            {"status":"SUCCESS","command":{"name":"usage","data":{"groups":[
              {"name":"Gemini Models","buckets":[
                {"name":"Weekly Limit Remaining","window":"weekly"},
                {"name":"Five Hour Limit Remaining","window":"5h","remaining_fraction":0.9}]}]}}}
            """;

        UsageWindow window = Assert.Single(AntigravityUsageParser.Parse(json));

        Assert.Equal("gemini-session", window.Id);
        Assert.Equal(10, window.UsedPercent, precision: 6);
    }

    [Theory]
    [InlineData("""{"status":"SUCCESS","response":"Gemini Models\tWeekly Limit Remaining\t41%"}""")]
    [InlineData("""{"status":"SUCCESS","command":{"name":"usage","data":{"groups":[]}}}""")]
    [InlineData("[]")]
    public void ParseRejectsOutputWithoutLimits(string json)
    {
        ProviderException exception = Assert.Throws<ProviderException>(() => AntigravityUsageParser.Parse(json));

        Assert.Equal(ProviderErrorCategory.InvalidResponse, exception.Category);
        Assert.Contains("agy update", exception.SafeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseReportsAFailedStatusAsUnavailable()
    {
        ProviderException exception = Assert.Throws<ProviderException>(() =>
            AntigravityUsageParser.Parse("""{"status":"ERROR","error":"backend unavailable"}"""));

        Assert.Equal(ProviderErrorCategory.Unavailable, exception.Category);
        Assert.DoesNotContain("backend unavailable", exception.SafeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public void ParseRejectsMalformedJson()
    {
        ProviderException exception = Assert.Throws<ProviderException>(() => AntigravityUsageParser.Parse("{not json"));

        Assert.Equal(ProviderErrorCategory.InvalidResponse, exception.Category);
    }
}
