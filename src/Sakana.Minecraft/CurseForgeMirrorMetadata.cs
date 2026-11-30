using System.Net;
using System.Text.Json;

namespace Sakana.Minecraft;

internal static class CurseForgeMirrorMetadata
{
    internal static async Task<JsonElement?> TryGetAsync(
        HttpClient http, long projectId, long? fileId, CancellationToken cancellationToken, bool reportNetworkFailures = false)
    {
        var path = FormattableString.Invariant($"/curseforge/v1/mods/{projectId}");
        if (fileId is long id)
        {
            path += FormattableString.Invariant($"/files/{id}");
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        var token = timeout.Token;
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://{SakanaNetworkHandler.McimHost}{path}");
        request.Headers.Accept.ParseAdd("application/json");
        request.Options.Set(SakanaNetworkHandler.AllowedRedirectHostsOptionKey, [SakanaNetworkHandler.McimHost]);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            if (!response.IsSuccessStatusCode)
            {
                if (reportNetworkFailures && (response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests ||
                    (int)response.StatusCode >= 500))
                {
                    response.EnsureSuccessStatusCode();
                }

                return null;
            }

            await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, token);
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: token);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("data", out var data) &&
                   data.ValueKind == JsonValueKind.Object &&
                   ReadInteger(data, "id") == (fileId ?? projectId)
                ? data.Clone()
                : null;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or IOException or JsonException or OperationCanceledException)
        {
            if (reportNetworkFailures && exception is not JsonException)
            {
                throw new HttpRequestException("暂时无法从 MCIM 查询 CurseForge 文件。", exception);
            }

            return null;
        }
    }

    internal static string? ReadString(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    internal static long? ReadInteger(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number)
            ? number
            : null;

    internal static bool ReadTrue(JsonElement data, string name) =>
        data.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;
}
