using System.Text.Json;
using Sakana.Domain;

namespace Sakana.Minecraft;

/// <summary>Resolves a public project ID to a CurseForge browser page on demand.</summary>
public sealed class CurseForgeFilePageResolver(HttpClient httpClient, NetworkRuntimeOptions? network = null)
{
    private const string LookupHost = "api.cfwidget.com";
    private const string OfficialHost = "www.curseforge.com";

    public async Task<Uri?> ResolveAsync(long projectId, long fileId, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(projectId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fileId);

        var source = network?.DownloadSource ?? DownloadSourcePreference.Official;
        if (source == DownloadSourcePreference.BmclApi &&
            await ResolveMcimPageAsync(projectId, fileId, cancellationToken) is { } mirrored)
        {
            return mirrored;
        }

        var page = await ResolveCfWidgetPageAsync(projectId, fileId, cancellationToken);
        return page ?? (source == DownloadSourcePreference.Auto
            ? await ResolveMcimPageAsync(projectId, fileId, cancellationToken)
            : null);
    }

    private async Task<Uri?> ResolveMcimPageAsync(long projectId, long fileId, CancellationToken cancellationToken)
    {
        return await CurseForgeMirrorMetadata.TryGetAsync(httpClient, projectId, fileId: null, cancellationToken) is { } projectData &&
            SakanaNetworkHandler.HasFreshMcimTimestamp(projectData) &&
            projectData.TryGetProperty("links", out var links) && links.ValueKind == JsonValueKind.Object
            ? CreateFilePage(CurseForgeMirrorMetadata.ReadString(links, "websiteUrl"), fileId)
            : null;
    }

    private async Task<Uri?> ResolveCfWidgetPageAsync(long projectId, long fileId, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        var token = deadline.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, FormattableString.Invariant($"https://{LookupHost}/{projectId}"));
        request.Headers.Accept.ParseAdd("application/json");
        request.Options.Set(SakanaNetworkHandler.AllowedRedirectHostsOptionKey, [LookupHost]);

        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            await response.Content.LoadIntoBufferAsync(4 * 1024 * 1024, token);
            await using var content = await response.Content.ReadAsStreamAsync(token);
            using var json = await JsonDocument.ParseAsync(content, cancellationToken: token);
            var project = json.RootElement;
            if (project.ValueKind != JsonValueKind.Object ||
                !project.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.Number || !id.TryGetInt64(out var actualProjectId) ||
                actualProjectId != projectId ||
                !project.TryGetProperty("urls", out var urls) || urls.ValueKind != JsonValueKind.Object ||
                !urls.TryGetProperty("curseforge", out var website) || website.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            return CreateFilePage(website.GetString(), fileId);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            return null;
        }
    }

    private static Uri? CreateFilePage(string? projectUrl, long fileId)
    {
        if (!Uri.TryCreate(projectUrl, UriKind.Absolute, out var projectPage) ||
            projectPage.Scheme != Uri.UriSchemeHttps || !projectPage.IsDefaultPort ||
            projectPage.UserInfo.Length != 0 ||
            projectPage.IdnHost is not (OfficialHost or "curseforge.com"))
        {
            return null;
        }

        var projectPath = projectPage.AbsolutePath.TrimEnd('/');
        var segments = projectPath.Split('/');
        if (segments is not ["", "minecraft", var category, var slug] ||
            !IsProjectPathSegment(category) || !IsProjectPathSegment(slug))
        {
            return null;
        }

        return new Uri(FormattableString.Invariant($"https://{OfficialHost}{projectPath}/files/{fileId}"));
    }

    private static bool IsProjectPathSegment(string value) =>
        value.Length > 0 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
