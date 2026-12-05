using System.ComponentModel;
using System.Text;
using UsageDeck.Core.Providers;
using UsageDeck.Infrastructure.Compatibility;
using UsageDeck.Infrastructure.Processes;

namespace UsageDeck.Infrastructure.Providers.Antigravity;

/// <summary>
/// Reads quota through `agy usage --json`, the Antigravity CLI's own usage command. agy answers it
/// from its backend without running a model, and uses the sign-in the installed CLI already has.
/// </summary>
public sealed class AntigravityUsageProvider(
    IBoundedProcessRunner processRunner,
    IExecutableLocator executableLocator,
    TimeProvider? timeProvider = null,
    ICliVersionReader? cliVersionReader = null) : IUsageProvider, ICliVersionProvider
{
    private const int MaximumResponseLength = 262_144;
    private const int MaximumStandardErrorLength = 4_096;
    private static readonly TimeSpan UsageTimeout = TimeSpan.FromSeconds(30);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;

    public ProviderId Id => ProviderId.Antigravity;

    public string DisplayName => "Antigravity";

    public async Task<string?> ReadCliVersionAsync(CancellationToken cancellationToken)
    {
        string? executablePath = executableLocator.FindExecutable("agy");
        if (executablePath is null || cliVersionReader is null)
        {
            return null;
        }

        return await cliVersionReader.ReadAsync(
            new ProcessStartSpec(executablePath, ["--version"]),
            cancellationToken).ConfigureAwait(false);
    }

    public async Task<ProviderSnapshot> FetchAsync(CancellationToken cancellationToken)
    {
        string? executablePath = executableLocator.FindExecutable("agy");
        if (executablePath is null)
        {
            throw new ProviderException(
                ProviderErrorCategory.NotInstalled,
                "Antigravity CLI is not installed or `agy` is not on PATH.");
        }

        string workingDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ApplicationIdentity.LocalDataDirectoryName,
            "AntigravityProbe");
        Directory.CreateDirectory(workingDirectory);

        ProcessStartSpec spec = new(
            executablePath,
            ["usage", "--json"],
            workingDirectory,
            new Dictionary<string, string?>
            {
                ["NO_COLOR"] = "1",

                // agy starts a detached background updater on launch, and on Windows that
                // updater's `agy --version` call opens a visible console window. agy only
                // honours the literal value "true" here; "1" is ignored.
                ["AGY_CLI_DISABLE_AUTO_UPDATE"] = "true",
            });

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(UsageTimeout);

        ProcessRunResult result;
        try
        {
            result = await processRunner.RunAsync(
                spec,
                MaximumResponseLength,
                MaximumStandardErrorLength,
                timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested)
        {
            throw new ProviderException(
                ProviderErrorCategory.Transient,
                "Antigravity did not return usage in time.",
                exception);
        }
        catch (ProcessOutputLimitExceededException exception)
        {
            throw new ProviderException(
                ProviderErrorCategory.InvalidResponse,
                "Antigravity returned a usage response that was too large to process safely.",
                exception);
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException or Win32Exception)
        {
            throw new ProviderException(
                ProviderErrorCategory.Unavailable,
                "Antigravity usage could not be read.",
                exception);
        }

        if (result.ExitCode != 0)
        {
            throw ExitFailure(result);
        }

        string output = Encoding.UTF8.GetString(result.StandardOutput);
        if (string.IsNullOrWhiteSpace(output))
        {
            throw new ProviderException(
                ProviderErrorCategory.InvalidResponse,
                "Antigravity did not return usage limits. " + AntigravityUsageParser.UpdateRequiredMessage);
        }

        DateTimeOffset capturedAt = this._timeProvider.GetUtcNow();
        return new ProviderSnapshot(
            this.Id,
            this.DisplayName,
            "Antigravity CLI",
            capturedAt,
            UsageDataState.Fresh,
            AntigravityUsageParser.Parse(output),
            coverage: UsageDataCoverage.SignedInAccount);
    }

    /// <summary>
    /// Standard error is only matched against agy's known messages and never shown, because it
    /// can carry account details.
    /// </summary>
    private static ProviderException ExitFailure(ProcessRunResult result)
    {
        string error = result.StandardError;
        if (error.Contains("sign in", StringComparison.OrdinalIgnoreCase)
            || error.Contains("not signed in", StringComparison.OrdinalIgnoreCase))
        {
            return new ProviderException(
                ProviderErrorCategory.AuthenticationRequired,
                AntigravityUsageParser.SignInRequiredMessage);
        }

        // Releases without the usage command reject it as an unexpected argument.
        if (error.Contains("unexpected argument", StringComparison.OrdinalIgnoreCase))
        {
            return new ProviderException(
                ProviderErrorCategory.Unavailable,
                AntigravityUsageParser.UpdateRequiredMessage);
        }

        return new ProviderException(
            ProviderErrorCategory.Unavailable,
            $"Antigravity could not show usage (exit code {result.ExitCode}).");
    }
}
