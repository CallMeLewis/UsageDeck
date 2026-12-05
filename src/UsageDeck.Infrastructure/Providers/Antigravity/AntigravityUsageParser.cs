using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using UsageDeck.Core.Providers;

namespace UsageDeck.Infrastructure.Providers.Antigravity;

/// <summary>
/// Reads the JSON that `agy usage --json` prints. Quota sits under <c>command.data.groups</c>:
/// one group per set of models that share limits, each with a weekly and a five-hour bucket.
/// </summary>
public static partial class AntigravityUsageParser
{
    public const string SignInRequiredMessage =
        "Antigravity needs you to sign in. Run `agy`, sign in, then refresh.";

    public const string UpdateRequiredMessage =
        "This Antigravity CLI can't report usage. Run `agy update`, then refresh.";

    private static readonly TimeSpan WeeklyDuration = TimeSpan.FromDays(7);
    private static readonly TimeSpan SessionDuration = TimeSpan.FromHours(5);

    public static IReadOnlyList<UsageWindow> Parse(string json)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(json);

        try
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw InvalidResponse();
            }

            if (TryGetProperty(root, "status", JsonValueKind.String) is { } status
                && !status.GetString()!.Equals("SUCCESS", StringComparison.OrdinalIgnoreCase))
            {
                throw new ProviderException(
                    ProviderErrorCategory.Unavailable,
                    "Antigravity could not return usage.");
            }

            if (TryGetProperty(root, "command", JsonValueKind.Object) is not { } command
                || TryGetProperty(command, "data", JsonValueKind.Object) is not { } data
                || TryGetProperty(data, "groups", JsonValueKind.Array) is not { } groups)
            {
                throw InvalidResponse();
            }

            List<UsageWindow> windows = [];
            HashSet<string> ids = new(StringComparer.Ordinal);
            foreach (JsonElement group in groups.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object
                    || TryGetProperty(group, "buckets", JsonValueKind.Array) is not { } buckets)
                {
                    continue;
                }

                string groupName = GroupName(TryGetString(group, "name"));
                foreach (JsonElement bucket in buckets.EnumerateArray())
                {
                    if (ParseBucket(groupName, bucket) is { } window && ids.Add(window.Id))
                    {
                        windows.Add(window);
                    }
                }
            }

            return windows.Count > 0 ? windows : throw InvalidResponse();
        }
        catch (JsonException exception)
        {
            throw new ProviderException(
                ProviderErrorCategory.InvalidResponse,
                "Antigravity returned usage that could not be read.",
                exception);
        }
    }

    private static UsageWindow? ParseBucket(string groupName, JsonElement bucket)
    {
        if (bucket.ValueKind != JsonValueKind.Object
            || TryGetProperty(bucket, "remaining_fraction", JsonValueKind.Number) is not { } fraction
            || !fraction.TryGetDouble(out double remaining)
            || !double.IsFinite(remaining))
        {
            return null;
        }

        (string? label, TimeSpan? duration) = TryGetString(bucket, "window")?.ToLowerInvariant() switch
        {
            "weekly" => ("weekly", WeeklyDuration),
            "5h" => ("session", SessionDuration),
            _ => (TryGetString(bucket, "name")?.Trim(), (TimeSpan?)null),
        };
        if (string.IsNullOrEmpty(label))
        {
            return null;
        }

        string displayName = $"{groupName} {label}";
        return new UsageWindow(
            Slug(displayName),
            displayName,
            Math.Clamp((1 - remaining) * 100, 0, 100),
            ParseReset(TryGetString(bucket, "reset_time")),
            duration);
    }

    /// <summary>Shortens agy's group names to the labels UsageDeck has always shown.</summary>
    private static string GroupName(string? name)
    {
        string trimmed = name?.Trim() ?? string.Empty;
        if (trimmed.Contains("Gemini", StringComparison.OrdinalIgnoreCase))
        {
            return "Gemini";
        }

        if (trimmed.Contains("Claude", StringComparison.OrdinalIgnoreCase)
            && trimmed.Contains("GPT", StringComparison.OrdinalIgnoreCase))
        {
            return "Claude + GPT";
        }

        string shortened = ModelsSuffixRegex().Replace(trimmed, string.Empty);
        return shortened.Length > 0 ? shortened : "Antigravity";
    }

    /// <summary>
    /// A bucket whose window has not started yet reports the Unix epoch, which is not a reset time.
    /// </summary>
    private static DateTimeOffset? ParseReset(string? value) =>
        DateTimeOffset.TryParse(
            value,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal,
            out DateTimeOffset reset)
        && reset.Year > 1970
            ? reset
            : null;

    private static string Slug(string value) =>
        NonAlphaNumericRegex().Replace(value.ToLowerInvariant(), "-").Trim('-');

    private static JsonElement? TryGetProperty(JsonElement element, string name, JsonValueKind kind) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == kind ? value : null;

    private static string? TryGetString(JsonElement element, string name) =>
        TryGetProperty(element, name, JsonValueKind.String)?.GetString();

    private static ProviderException InvalidResponse() =>
        new(ProviderErrorCategory.InvalidResponse, "Antigravity did not return usage limits. " + UpdateRequiredMessage);

    [GeneratedRegex("[^a-z0-9]+", RegexOptions.IgnoreCase)]
    private static partial Regex NonAlphaNumericRegex();

    [GeneratedRegex("\\s+models?$", RegexOptions.IgnoreCase)]
    private static partial Regex ModelsSuffixRegex();
}
