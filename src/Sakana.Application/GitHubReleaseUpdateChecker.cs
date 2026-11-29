using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sakana.Application;

public sealed record GitHubReleaseCheckResult(
    bool HasRelease,
    bool IsUpdateAvailable,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseTitle,
    string? ReleaseNotes,
    string? HtmlUrl,
    DateTimeOffset? PublishedAtUtc);

public static class GitHubReleaseUpdateChecker
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    public static async Task<GitHubReleaseCheckResult> CheckLatestReleaseAsync(
        HttpClient httpClient,
        string owner,
        string repo,
        Version currentVersion,
        CancellationToken cancellationToken = default)
    {
        var currentStr = currentVersion.ToString(currentVersion.Build < 0 ? 2 : currentVersion.Revision > 0 ? 4 : 3);
        var repository = $"{Uri.EscapeDataString(owner)}/{Uri.EscapeDataString(repo)}";
        var uri = new Uri($"https://api.github.com/repos/{repository}/releases/latest");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        if (req.Headers.UserAgent.Count == 0 && httpClient.DefaultRequestHeaders.UserAgent.Count == 0)
        {
            req.Headers.UserAgent.ParseAdd($"Sakana/{currentStr} (+https://github.com/Mashiro1024/sakana-launcher)");
        }

        using var resp = await httpClient.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            return new GitHubReleaseCheckResult(
                HasRelease: false,
                IsUpdateAvailable: false,
                CurrentVersion: currentStr,
                LatestVersion: null,
                ReleaseTitle: null,
                ReleaseNotes: null,
                HtmlUrl: $"https://github.com/{repository}/releases",
                PublishedAtUtc: null);
        }

        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(timeout.Token);
        var dto = JsonSerializer.Deserialize<GitHubReleaseDto>(json, JsonOptions)
            ?? throw new InvalidDataException("GitHub 返回了空的发布信息。");

        var latestTag = string.IsNullOrWhiteSpace(dto.TagName) ? dto.Name : dto.TagName;
        var isNewer = IsNewerVersion(currentVersion, latestTag);
        var notes = string.IsNullOrWhiteSpace(dto.Body)
            ? null
            : dto.Body.Length > 600 ? dto.Body[..597] + "…" : dto.Body;

        return new GitHubReleaseCheckResult(
            HasRelease: true,
            IsUpdateAvailable: isNewer,
            CurrentVersion: currentStr,
            LatestVersion: latestTag,
            ReleaseTitle: string.IsNullOrWhiteSpace(dto.Name) ? latestTag : dto.Name,
            ReleaseNotes: notes,
            HtmlUrl: Uri.TryCreate(dto.HtmlUrl, UriKind.Absolute, out var releaseUri) &&
                releaseUri.Scheme == Uri.UriSchemeHttps && releaseUri.IsDefaultPort &&
                releaseUri.IdnHost.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
                releaseUri.UserInfo.Length == 0 &&
                releaseUri.AbsolutePath.StartsWith($"/{repository}/releases/", StringComparison.OrdinalIgnoreCase)
                    ? releaseUri.AbsoluteUri
                    : $"https://github.com/{repository}/releases",
            PublishedAtUtc: dto.PublishedAt);
    }

    public static bool IsNewerVersion(Version currentVersion, string? candidateTag)
    {
        if (!TryParseSemanticVersion(candidateTag, out var candidate))
        {
            return false;
        }

        var normalizedCurrent = new Version(
            currentVersion.Major,
            currentVersion.Minor,
            Math.Max(0, currentVersion.Build),
            Math.Max(0, currentVersion.Revision));
        return candidate > normalizedCurrent;
    }

    public static bool TryParseSemanticVersion(string? rawTag, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(rawTag)) return false;

        var cleaned = rawTag.Trim();
        if (cleaned[0] is 'v' or 'V')
        {
            cleaned = cleaned[1..];
        }

        var suffixIdx = cleaned.IndexOfAny(['-', '+']);
        var numericVersion = suffixIdx < 0 ? cleaned : cleaned[..suffixIdx];
        if (numericVersion.Any(character => character != '.' && !char.IsAsciiDigit(character)) ||
            !Version.TryParse(numericVersion, out var parsed))
        {
            return false;
        }
        if (suffixIdx >= 0 &&
            (suffixIdx == cleaned.Length - 1 ||
             cleaned[(suffixIdx + 1)..].Any(character => !char.IsAsciiLetterOrDigit(character) && character is not ('.' or '-' or '+'))))
        {
            return false;
        }

        version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
        return true;
    }

    private sealed class GitHubReleaseDto
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("body")]
        public string? Body { get; init; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; init; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; init; }
    }
}
