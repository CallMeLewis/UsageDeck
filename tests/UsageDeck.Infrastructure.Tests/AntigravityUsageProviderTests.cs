using System.Text;
using UsageDeck.Core.Providers;
using UsageDeck.Infrastructure.Processes;
using UsageDeck.Infrastructure.Providers.Antigravity;

namespace UsageDeck.Infrastructure.Tests;

public sealed class AntigravityUsageProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FetchRunsTheUsageCommandWithJsonOutput()
    {
        FakeProcessRunner runner = new(AntigravityUsageParserTests.UsageJson);
        AntigravityUsageProvider provider = new(runner, new StubExecutableLocator("C:\\tools\\agy.exe"), new FixedTimeProvider(Now));

        ProviderSnapshot snapshot = await provider.FetchAsync(CancellationToken.None);

        Assert.Equal(ProviderId.Antigravity, snapshot.ProviderId);
        Assert.Equal("Antigravity CLI", snapshot.SourceDescription);
        Assert.Equal(UsageDataCoverage.SignedInAccount, snapshot.Coverage);
        Assert.Equal(Now, snapshot.CapturedAt);
        Assert.Equal(4, snapshot.UsageWindows.Count);
        Assert.Equal("C:\\tools\\agy.exe", runner.StartSpec?.ExecutablePath);
        Assert.Equal(["usage", "--json"], runner.StartSpec?.Arguments);
        Assert.EndsWith("AntigravityProbe", runner.StartSpec?.WorkingDirectory, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FetchTurnsOffAgyBackgroundUpdater()
    {
        FakeProcessRunner runner = new(AntigravityUsageParserTests.UsageJson);
        AntigravityUsageProvider provider = new(runner, new StubExecutableLocator("C:\\tools\\agy.exe"));

        await provider.FetchAsync(CancellationToken.None);

        // agy ignores "1" for this variable. Only the literal "true" stops its background
        // updater, which otherwise opens a console window on Windows.
        Assert.Equal("true", runner.StartSpec?.Environment?["AGY_CLI_DISABLE_AUTO_UPDATE"]);
    }

    [Fact]
    public async Task FetchReportsMissingCliAsNotInstalled()
    {
        AntigravityUsageProvider provider = new(new FakeProcessRunner("unused"), new StubExecutableLocator(null));

        ProviderException exception = await Assert.ThrowsAsync<ProviderException>(() =>
            provider.FetchAsync(CancellationToken.None));

        Assert.Equal(ProviderErrorCategory.NotInstalled, exception.Category);
    }

    [Fact]
    public async Task FetchReportsASignedOutCliAsNeedingSignIn()
    {
        AntigravityUsageProvider provider = new(
            new FakeProcessRunner(
                string.Empty,
                exitCode: 1,
                standardError: "Error: Please sign in to view account usage. Launch the CLI without arguments to sign in."),
            new StubExecutableLocator("C:\\tools\\agy.exe"));

        ProviderException exception = await Assert.ThrowsAsync<ProviderException>(() =>
            provider.FetchAsync(CancellationToken.None));

        Assert.Equal(ProviderErrorCategory.AuthenticationRequired, exception.Category);
        Assert.Equal(AntigravityUsageParser.SignInRequiredMessage, exception.SafeMessage);
    }

    [Fact]
    public async Task FetchAsksForAnUpdateWhenAgyHasNoUsageCommand()
    {
        AntigravityUsageProvider provider = new(
            new FakeProcessRunner(string.Empty, exitCode: 2, standardError: "Error: unexpected argument \"usage\"."),
            new StubExecutableLocator("C:\\tools\\agy.exe"));

        ProviderException exception = await Assert.ThrowsAsync<ProviderException>(() =>
            provider.FetchAsync(CancellationToken.None));

        Assert.Equal(ProviderErrorCategory.Unavailable, exception.Category);
        Assert.Equal(AntigravityUsageParser.UpdateRequiredMessage, exception.SafeMessage);
    }

    [Fact]
    public async Task FetchDoesNotSurfaceUnknownErrorOutput()
    {
        AntigravityUsageProvider provider = new(
            new FakeProcessRunner(string.Empty, exitCode: 1, standardError: "Error: account someone@example.com is blocked"),
            new StubExecutableLocator("C:\\tools\\agy.exe"));

        ProviderException exception = await Assert.ThrowsAsync<ProviderException>(() =>
            provider.FetchAsync(CancellationToken.None));

        Assert.Equal(ProviderErrorCategory.Unavailable, exception.Category);
        Assert.DoesNotContain("example.com", exception.SafeMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FetchReportsATimeoutAsTransient()
    {
        AntigravityUsageProvider provider = new(
            new FakeProcessRunner("unused", throwTimeout: true),
            new StubExecutableLocator("C:\\tools\\agy.exe"));

        ProviderException exception = await Assert.ThrowsAsync<ProviderException>(() =>
            provider.FetchAsync(CancellationToken.None));

        Assert.Equal(ProviderErrorCategory.Transient, exception.Category);
    }

    [Fact]
    public async Task FetchPreservesCallerCancellation()
    {
        AntigravityUsageProvider provider = new(
            new FakeProcessRunner("unused"),
            new StubExecutableLocator("C:\\tools\\agy.exe"));
        using CancellationTokenSource cancellation = new();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => provider.FetchAsync(cancellation.Token));
    }

    private sealed class StubExecutableLocator(string? path) : IExecutableLocator
    {
        public string? FindExecutable(string executableName) => executableName == "agy" ? path : null;
    }

    private sealed class FakeProcessRunner(
        string response,
        int exitCode = 0,
        string standardError = "",
        bool throwTimeout = false) : IBoundedProcessRunner
    {
        public ProcessStartSpec? StartSpec { get; private set; }

        public Task<ProcessRunResult> RunAsync(
            ProcessStartSpec spec,
            int maximumStandardOutputBytes,
            int maximumStandardErrorBytes,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            this.StartSpec = spec;
            if (throwTimeout)
            {
                throw new OperationCanceledException();
            }

            return Task.FromResult(new ProcessRunResult(Encoding.UTF8.GetBytes(response), exitCode, standardError));
        }
    }

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
