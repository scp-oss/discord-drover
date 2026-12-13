using System;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DroverSwitch.Services;

/// <summary>
/// Looks at the repo's published GitHub releases for the newest tag matching "drover-switch-vX.Y.Z"
/// and compares it against this build's own <see cref="Version"/> csproj property (which also drives
/// AssemblyVersion - see DroverSwitch.csproj). Non-fatal by design: any failure (offline, API rate
/// limit, GitHub down) just means "no update found this time," never an error the user has to deal with.
/// </summary>
public static class UpdateChecker
{
    private const string ReleasesApiUrl = "https://api.github.com/repos/scp-oss/discord-drover/releases";
    private const string TagPrefix = "drover-switch-v";

    public readonly record struct Result(bool HasUpdate, string? Tag, string? ReleaseUrl, string? SetupDownloadUrl);

    // Checked every 30 s. The REST API allows only 60 unauthenticated requests/hour (304s count too), so the
    // periodic check reads the public releases Atom feed on github.com instead - no API quota - and builds the
    // asset URL from the tag. The API stays as a fallback if the feed can't be read or parsed.
    private const string ReleasesFeedUrl = "https://github.com/scp-oss/discord-drover/releases.atom";
    private const string RepoUrl = "https://github.com/scp-oss/discord-drover";
    private static readonly HttpClient Http = CreateClient();
    private static readonly System.Text.RegularExpressions.Regex FeedTag =
        new(@"/releases/tag/(drover-switch-v\d+\.\d+\.\d+)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        // GitHub's API requires a User-Agent on every request, or it rejects with 403.
        http.DefaultRequestHeaders.UserAgent.ParseAdd("DroverSwitch-UpdateChecker");
        return http;
    }

    private static async Task<Result?> CheckFeedAsync(CancellationToken ct)
    {
        try
        {
            var xml = await Http.GetStringAsync(ReleasesFeedUrl, ct);
            Version? best = null;
            string? bestTag = null;
            foreach (System.Text.RegularExpressions.Match m in FeedTag.Matches(xml))
            {
                var tag = m.Groups[1].Value;
                if (Version.TryParse(tag[TagPrefix.Length..], out var v) && (best is null || v > best))
                {
                    best = v;
                    bestTag = tag;
                }
            }
            if (best is null)
                return null;
            var current = typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);
            return best > current
                ? new Result(true, bestTag, $"{RepoUrl}/releases/tag/{bestTag}", $"{RepoUrl}/releases/download/{bestTag}/DroverSwitchSetup.exe")
                : default(Result);
        }
        catch
        {
            return null;
        }
    }

    public static async Task<Result> CheckAsync(CancellationToken ct = default)
    {
        if (await CheckFeedAsync(ct) is { } fromFeed)
            return fromFeed;

        try
        {
            var json = await Http.GetStringAsync(ReleasesApiUrl, ct);
            using var doc = JsonDocument.Parse(json);

            Version? bestVersion = null;
            string? bestTag = null;
            string? bestUrl = null;
            string? bestSetupUrl = null;

            foreach (var release in doc.RootElement.EnumerateArray())
            {
                if (GetBool(release, "draft") || GetBool(release, "prerelease"))
                    continue;

                var tag = GetString(release, "tag_name");
                if (tag is null || !tag.StartsWith(TagPrefix, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (!Version.TryParse(tag[TagPrefix.Length..], out var version))
                    continue;

                if (bestVersion is null || version > bestVersion)
                {
                    bestVersion = version;
                    bestTag = tag;
                    bestUrl = GetString(release, "html_url");
                    bestSetupUrl = FindSetupAssetUrl(release);
                }
            }

            var current = typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0, 0, 0);
            if (bestVersion is not null && bestVersion > current && bestUrl is not null)
                return new Result(true, bestTag, bestUrl, bestSetupUrl);

            return default;
        }
        catch
        {
            return default;
        }
    }

    private static string? FindSetupAssetUrl(JsonElement release)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return null;

        foreach (var asset in assets.EnumerateArray())
        {
            if (string.Equals(GetString(asset, "name"), "DroverSwitchSetup.exe", StringComparison.OrdinalIgnoreCase))
                return GetString(asset, "browser_download_url");
        }

        return null;
    }

    private static bool GetBool(JsonElement element, string name) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.True;

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()
            : null;
}
