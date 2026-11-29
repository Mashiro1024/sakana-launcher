using System.IO.Compression;
using System.Net;
using System.Text;

namespace Sakana.Tests;

internal sealed class TestRunner
{
    public int Passed { get; private set; }
    public int Failed { get; private set; }

    public async Task CheckAsync(string name, Func<Task> check)
    {
        try
        {
            await check();
            Passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            Failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    public static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Assertion failed: " + message);
    }

    public static void CreateZip(string path, Dictionary<string, string> entries)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = archive.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write(content);
        }
    }
}

internal sealed class StaticJsonHandler(HttpStatusCode status, string json) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        });
}

internal sealed class SyntheticRangeHandler(byte[] data, bool reportMismatchedLength = false) : HttpMessageHandler
{
    public int RangeRequestCount;

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.Headers.Range?.Ranges.FirstOrDefault() is { From: long from, To: long to })
        {
            Interlocked.Increment(ref RangeRequestCount);
            TestRunner.Assert(request.Headers.AcceptEncoding.Any(encoding => encoding.Value == "identity"),
                "Range downloads must request identity encoding.");
            var slice = data.AsSpan((int)from, (int)(to - from + 1)).ToArray();
            var resp = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(slice)
            };
            resp.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(
                from, to, data.Length + (reportMismatchedLength ? 1 : 0));
            return Task.FromResult(resp);
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new ByteArrayContent(data)
        });
    }
}

internal sealed class MirrorArtifactResponseHandler(byte[] officialBody) : HttpMessageHandler
{
    public readonly List<string> Hosts = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var host = request.RequestUri!.Host;
        Hosts.Add(host);
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new ByteArrayContent(host == "bmclapi2.bangbang93.com" ? [1] : officialBody)
        });
    }
}

internal sealed class HostRecordingHandler(List<string> recordedHosts) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (request.RequestUri is { } uri)
        {
            lock (recordedHosts)
            {
                recordedHosts.Add(uri.Host);
            }
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            RequestMessage = request,
            Content = new ByteArrayContent([])
        });
    }
}

internal sealed class Mirror404FallbackHandler(List<string> recordedHosts, HttpStatusCode officialStatus = HttpStatusCode.OK) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var host = request.RequestUri?.Host ?? string.Empty;
        lock (recordedHosts)
        {
            recordedHosts.Add(host);
        }

        if (string.Equals(host, "bmclapi2.bangbang93.com", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
        }

        return Task.FromResult(new HttpResponseMessage(officialStatus)
        {
            RequestMessage = request,
            Content = new StringContent("0123456789abcdef0123456789abcdef01234567")
        });
    }
}

internal sealed class BmclLoaderJsonHandler(List<string> recordedUrls) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
        lock (recordedUrls)
        {
            recordedUrls.Add(url);
        }

        if (url.Contains("/neoforge/list/1.21.1", StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent("""[{"version":"21.1.267"},{"version":"21.1.268"}]""")
            });
        }

        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request });
    }
}

internal sealed class ModrinthDirection2MockHandler(
    string expectedTrackedSha512,
    string expectedDepFileName,
    byte[] depJarBytes,
    string depSha1,
    string depSha512) : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
        if (request.Method == HttpMethod.Post && url.EndsWith("/v2/version_files", StringComparison.OrdinalIgnoreCase))
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (body.Contains(expectedTrackedSha512, StringComparison.OrdinalIgnoreCase))
            {
                var json = $$"""
                {
                  "{{expectedTrackedSha512}}": {
                    "id": "verLocal1",
                    "project_id": "projLocal1",
                    "name": "Local Mod 1.0.0",
                    "version_number": "1.0.0",
                    "version_type": "release",
                    "date_published": "2026-01-01T00:00:00Z",
                    "downloads": 1000,
                    "game_versions": ["1.21.1"],
                    "loaders": ["neoforge"],
                    "environment": "client_and_server",
                    "files": [
                      {
                        "filename": "local-pack-mod.jar",
                        "url": "https://cdn.modrinth.com/data/projLocal1/versions/verLocal1/local-pack-mod.jar",
                        "primary": true,
                        "size": 128,
                        "hashes": { "sha512": "{{expectedTrackedSha512}}" }
                      }
                    ],
                    "dependencies": []
                  }
                }
                """;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json")
            };
        }

        if (url.Contains("/v2/project/architectury-api/version", StringComparison.OrdinalIgnoreCase))
        {
            var json = $$"""
            [
              {
                "id": "verArch13",
                "project_id": "lhGA9TYQ",
                "name": "Architectury 13.0.11",
                "version_number": "13.0.11",
                "version_type": "release",
                "date_published": "2026-02-01T00:00:00Z",
                "downloads": 500000,
                "game_versions": ["1.21.1"],
                "loaders": ["neoforge"],
                "environment": "unknown",
                "files": [
                  {
                    "filename": "{{expectedDepFileName}}",
                    "url": "https://cdn.modrinth.com/data/lhGA9TYQ/versions/verArch13/{{expectedDepFileName}}",
                    "primary": true,
                    "size": {{depJarBytes.Length}},
                    "hashes": { "sha1": "{{depSha1}}", "sha512": "{{depSha512}}" }
                  }
                ],
                "dependencies": []
              }
            ]
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        }

        if (url.EndsWith("/v2/version/verArch13", StringComparison.OrdinalIgnoreCase))
        {
            var json = $$"""
            {
              "id": "verArch13",
              "project_id": "lhGA9TYQ",
              "name": "Architectury 13.0.11",
              "version_number": "13.0.11",
              "version_type": "release",
              "date_published": "2026-02-01T00:00:00Z",
              "downloads": 500000,
              "game_versions": ["1.21.1"],
              "loaders": ["neoforge"],
              "environment": "unknown",
              "files": [
                {
                  "filename": "{{expectedDepFileName}}",
                  "url": "https://cdn.modrinth.com/data/lhGA9TYQ/versions/verArch13/{{expectedDepFileName}}",
                  "primary": true,
                  "size": {{depJarBytes.Length}},
                  "hashes": { "sha1": "{{depSha1}}", "sha512": "{{depSha512}}" }
                }
              ],
              "dependencies": []
            }
            """;
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json")
            };
        }

        if (url.Contains("cdn.modrinth.com/data/lhGA9TYQ", StringComparison.OrdinalIgnoreCase))
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new ByteArrayContent(depJarBytes)
            };
        }

        if (url.Contains("/v2/search?", StringComparison.OrdinalIgnoreCase))
        {
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = new StringContent("""{"hits":[],"offset":0,"limit":25,"total_hits":0}""", System.Text.Encoding.UTF8, "application/json")
            };
        }

        return new HttpResponseMessage(HttpStatusCode.NotFound) { RequestMessage = request };
    }
}
