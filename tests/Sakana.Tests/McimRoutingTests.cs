using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text;
using Sakana.Domain;
using Sakana.Minecraft;

namespace Sakana.Tests;

internal static class McimRoutingTests
{
    private const string OfficialHost = "api.modrinth.com";
    private const string MirrorHost = "mod.mcimirror.top";
    private const string OfficialRoot = "https://" + OfficialHost;
    private const string MirrorRoot = "https://" + MirrorHost + "/modrinth";
    private const string SearchResponse = """{"hits":[],"offset":0,"limit":20,"total_hits":0}""";

    public static async Task RunAllAsync(TestRunner runner)
    {
        await runner.CheckAsync("Discover advances by the catalog page size and respects the supported offset range", () =>
        {
            var firstPage = new ModrinthProjectSearchPage([], Offset: 0, Limit: 25, TotalHits: 72);
            var secondPage = firstPage with { Offset = firstPage.NextOffset!.Value };
            var thirdPage = secondPage with { Offset = secondPage.NextOffset!.Value };
            TestRunner.Assert(firstPage is { PreviousOffset: null, NextOffset: 25, PageNumber: 1, PageCount: 3 } &&
                secondPage is { PreviousOffset: 0, NextOffset: 50, PageNumber: 2 } &&
                thirdPage is { PreviousOffset: 25, NextOffset: null, PageNumber: 3 },
                "A 25-result page must never reuse offsets from an earlier page.");
            var capped = firstPage with { Offset = ModrinthProjectSearchPage.MaximumOffset, TotalHits = 19_403 };
            TestRunner.Assert(capped.PageNumber == capped.PageCount && capped.NextOffset is null,
                "Next page must disable at the catalog's maximum offset.");
            return Task.CompletedTask;
        });

        await runner.CheckAsync("BMCLAPI setting routes eligible Modrinth metadata to MCIM with a short user agent", async () =>
        {
            var stamp = DateTimeOffset.UtcNow.ToString("O");
            (string Path, string Body)[] metadata =
            [
                ("/v2/search?query=Shader%20%2B%20Maps&offset=20", SearchResponse),
                ("/v2/project/scope-pack", $$"""{"id":"scope123","checked_at":"{{stamp}}"}"""),
                ("/v2/project/scope-pack/version?loaders=%5B%22neoforge%22%5D",
                    $$"""[{"id":"VerScope","sync_at":"{{stamp}}","files":[{"url":"https://cdn.modrinth.com/data/scope123/versions/VerScope/scope.mrpack"}]}]""")
            ];
            foreach (var (path, body) in metadata)
            {
                var transport = new RecordingTransport(_ => Json(HttpStatusCode.OK, body));
                using var http = CreateClient(DownloadSourcePreference.BmclApi, transport);
                using var request = GetOptedIn(OfficialRoot + path);
                using var response = await http.SendAsync(request);
                var sent = transport.Requests.Single();
                TestRunner.Assert(sent.Uri.AbsoluteUri == MirrorRoot + path,
                    $"MCIM should get the original path and query. Observed: {sent.Uri}");
                TestRunner.Assert(sent.UserAgent == $"Sakana/{SakanaNetworkHandler.UserAgentVersion}",
                    $"The MCIM user agent must have no product comment. Observed: {sent.UserAgent}");
                TestRunner.Assert(await response.Content.ReadAsStringAsync() == body,
                    "Returning metadata must preserve values such as official Modrinth CDN URLs.");
            }
        });

        await runner.CheckAsync("MCIM mirror misses fall back to the official metadata endpoint and normal user agent", async () =>
        {
            var transport = new RecordingTransport(request => request.RequestUri!.Host == MirrorHost
                ? Json(HttpStatusCode.NotFound, "{}")
                : Json(HttpStatusCode.OK, SearchResponse));
            using var http = CreateClient(DownloadSourcePreference.BmclApi, transport);
            var standardAgent = http.DefaultRequestHeaders.UserAgent.ToString();
            using var request = GetOptedIn(OfficialRoot + "/v2/search?query=test");
            using var response = await http.SendAsync(request);
            TestRunner.Assert(response.StatusCode == HttpStatusCode.OK && await response.Content.ReadAsStringAsync() == SearchResponse,
                "A 404 from the mirror must return the official response.");
            TestRunner.Assert(transport.Requests.Select(sent => sent.Uri.Host).SequenceEqual([MirrorHost, OfficialHost]),
                "A mirror miss should try each endpoint exactly once.");
            TestRunner.Assert(transport.Requests.ElementAt(1).UserAgent == standardAgent,
                "The mirror's short user agent must not replace the official request's user agent.");
        });

        await runner.CheckAsync("MCIM keeps unopted, unsupported, authenticated and download traffic on its original endpoint", async () =>
        {
            var transport = new RecordingTransport(_ => Json(HttpStatusCode.OK, SearchResponse));
            using var http = CreateClient(DownloadSourcePreference.BmclApi, transport);
            var versionHash = new string('a', 40);
            using var unopted = new HttpRequestMessage(HttpMethod.Get, OfficialRoot + "/v2/search?query=test");
            using var bulkVersions = GetOptedIn(OfficialRoot + "/v2/versions?ids=%5B%22VerScope%22%5D");
            using var exactVersion = GetOptedIn(OfficialRoot + "/v2/version/VerScope");
            using var versionFile = GetOptedIn(OfficialRoot + "/v2/version_file/" + versionHash);
            using var cdn = GetOptedIn("https://cdn.modrinth.com/data/scope123/versions/VerScope/mod.jar");
            using var post = new HttpRequestMessage(HttpMethod.Post, OfficialRoot + "/v2/search");
            post.Options.Set(MetadataOptInKey, true);
            using var authorized = GetOptedIn(OfficialRoot + "/v2/project/scope-pack");
            authorized.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "fixture-only");
            using var cookie = GetOptedIn(OfficialRoot + "/v2/search?query=test");
            cookie.Headers.Add("Cookie", "fixture-only=session");

            HttpRequestMessage[] originalRequests = [unopted, bulkVersions, exactVersion, versionFile, cdn, post, authorized, cookie];
            foreach (var request in originalRequests)
            {
                using var response = await http.SendAsync(request);
                response.EnsureSuccessStatusCode();
            }

            TestRunner.Assert(transport.Requests.Select(sent => (sent.Method, sent.Uri))
                    .SequenceEqual(originalRequests.Select(original => (original.Method, original.RequestUri!))),
                "Requests outside MCIM's metadata scope must keep their original endpoint and method.");

            foreach (var source in new[] { DownloadSourcePreference.Official, DownloadSourcePreference.Auto })
            {
                var directTransport = new RecordingTransport(_ => Json(HttpStatusCode.OK, SearchResponse));
                using var direct = CreateClient(source, directTransport);
                using var request = GetOptedIn(OfficialRoot + "/v2/search?query=test");
                using var response = await direct.SendAsync(request);
                TestRunner.Assert(directTransport.Requests.Single().Uri.Host == OfficialHost,
                    $"{source} must leave this request on the official Modrinth endpoint.");
            }
        });

        await runner.CheckAsync("Auto uses official Modrinth first and one MCIM fallback for transient failures", async () =>
        {
            HttpStatusCode[] statuses =
            [
                HttpStatusCode.OK, HttpStatusCode.NotFound, HttpStatusCode.Unauthorized,
                HttpStatusCode.RequestTimeout, HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable
            ];
            foreach (var status in statuses)
            {
                var transport = new RecordingTransport(request => Json(
                    request.RequestUri!.Host == OfficialHost ? status : HttpStatusCode.OK, SearchResponse));
                using var http = CreateClient(DownloadSourcePreference.Auto, transport);
                using var request = GetOptedIn(OfficialRoot + "/v2/search?query=test");
                using var response = await http.SendAsync(request);
                var expectMirror = status is HttpStatusCode.RequestTimeout or
                    HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable;
                string[] expectedHosts = expectMirror ? [OfficialHost, MirrorHost] : [OfficialHost];
                TestRunner.Assert(transport.Requests.Select(sent => sent.Uri.Host).SequenceEqual(expectedHosts) &&
                    transport.Requests.All(sent => sent.Method == HttpMethod.Get),
                    $"Auto must use the official endpoint first, with only a transient fallback. Status: {(int)status}");
                TestRunner.Assert(response.StatusCode == (expectMirror ? HttpStatusCode.OK : status),
                    "Auto must return the healthy source response or the original non-retriable status.");
            }
        });

        await runner.CheckAsync("Discover modpack search opts in to the selected MCIM metadata route", async () =>
        {
            const string packSearch = """
                {"hits":[{"project_id":"scope123","slug":"scope-pack","title":"Test Pack","project_type":"modpack"}],"offset":0,"limit":20,"total_hits":1}
                """;
            var transport = new RecordingTransport(_ => Json(HttpStatusCode.OK, packSearch));
            using var http = CreateClient(DownloadSourcePreference.BmclApi, transport);
            var catalog = new ModrinthModCatalog(http, Path.GetTempPath(), null!, null!);
            var result = await catalog.SearchModpacksAsync("冷门 + 测试", "relevance", 0, gameVersion: "1.21.1", loader: "neoforge");
            var sent = transport.Requests.Single();
            TestRunner.Assert(sent.Uri.Host == MirrorHost && sent.Uri.AbsolutePath == "/modrinth/v2/search" &&
                Uri.UnescapeDataString(sent.Uri.Query).Contains("query=冷门 + 测试", StringComparison.Ordinal),
                "The real Discover client should opt in to the mirror and preserve the search term.");
            TestRunner.Assert(result.Projects.Count == 1 && result.TotalHits == 1,
                "The existing catalog should parse the mirror's Modrinth-compatible results.");
        });

        await runner.CheckAsync("MCIM falls back for stale cached metadata", async () =>
        {
            const string official = """{"id":"scope123","title":"Official result"}""";
            const string stale = """{"id":"scope123","title":"Stale result","sync_at":"2020-01-01T00:00:00Z","checked_at":"2020-01-02T00:00:00Z"}""";
            var transport = new RecordingTransport(request => Json(HttpStatusCode.OK,
                request.RequestUri!.Host == MirrorHost ? stale : official));
            using var http = CreateClient(DownloadSourcePreference.BmclApi, transport);
            using var request = GetOptedIn(OfficialRoot + "/v2/project/scope123");
            using var response = await http.SendAsync(request);
            TestRunner.Assert(await response.Content.ReadAsStringAsync() == official &&
                transport.Requests.Select(sent => sent.Uri.Host).SequenceEqual([MirrorHost, OfficialHost]),
                "An expired cache entry must be replaced by one official lookup.");
        });

        await runner.CheckAsync("Official source never selects BMCLAPI or MCIM for upstream game and mod metadata", async () =>
        {
            var transport = new RecordingTransport(_ => Json(HttpStatusCode.OK, "{}"));
            using var http = CreateClient(DownloadSourcePreference.Official, transport);
            string[] urls =
            [
                "https://piston-meta.mojang.com/mc/game/version_manifest_v2.json",
                "https://resources.download.minecraft.net/01/metadata",
                "https://meta.fabricmc.net/v2/versions/loader/1.21.1",
                "https://maven.minecraftforge.net/net/minecraftforge/forge/maven-metadata.xml",
                "https://maven.neoforged.net/releases/net/neoforged/neoforge/maven-metadata.xml",
                OfficialRoot + "/v2/search?query=sodium",
                "https://cdn.modrinth.com/data/scope/versions/version/scope.jar"
            ];
            foreach (var url in urls)
            {
                using var request = GetOptedIn(url);
                using var response = await http.SendAsync(request);
                response.EnsureSuccessStatusCode();
            }

            TestRunner.Assert(transport.Requests.Select(sent => sent.Uri.AbsoluteUri).SequenceEqual(urls),
                "The fixed official setting must use the original upstream URLs.");
        });

        await runner.CheckAsync("CurseForge preserves manual files and chooses the approved CDN route by source", async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "sakana-cf-mcim-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                foreach (var source in new[] { DownloadSourcePreference.Official, DownloadSourcePreference.Auto, DownloadSourcePreference.BmclApi })
                {
                    const string cdnHost = "edge.forgecdn.net";
                    const string jarPath = "/files/6382/651/sodium.jar";
                    var sourceRoot = Path.Combine(root, source.ToString());
                    TestRunner.CreateZip(Path.Combine(sourceRoot, "source.zip"), new()
                    {
                        ["manifest.json"] = """
                            {"manifestType":"minecraftModpack","name":"Mirror Pack","minecraft":{"version":"1.21.1","modLoaders":[]},
                            "files":[{"projectID":394468,"fileID":6382651},{ "projectID":1733601,"fileID":9099256},{"projectID":44,"fileID":7788}]}
                            """
                    });
                    var body = Encoding.UTF8.GetBytes("fixture JAR bytes");
                    var sha = Convert.ToHexString(SHA1.HashData(body));
                    var fresh = DateTimeOffset.UtcNow.ToString("O");
                    var unavailable = false;
                    var transport = new RecordingTransport(request => (request.RequestUri!.Host, request.RequestUri.AbsolutePath) switch
                    {
                        (MirrorHost, "/curseforge/v1/mods/394468") when unavailable => Json(HttpStatusCode.ServiceUnavailable, "{}"),
                        (MirrorHost, "/curseforge/v1/mods/394468") =>
                            Json(HttpStatusCode.OK, $$"""{"data":{"id":394468,"allowModDistribution":true,"checked_at":"{{fresh}}"} }"""),
                        (MirrorHost, "/curseforge/v1/mods/1733601") =>
                            Json(HttpStatusCode.OK, $$"""{"data":{"id":1733601,"allowModDistribution":false,"checked_at":"{{fresh}}"} }"""),
                        (MirrorHost, "/curseforge/v1/mods/44") =>
                            Json(HttpStatusCode.OK, $$"""{"data":{"id":44,"allowModDistribution":true,"checked_at":"{{fresh}}"} }"""),
                        (MirrorHost, "/curseforge/v1/mods/44/files/7788") =>
                            Json(HttpStatusCode.OK, """{"data":{"id":7788,"modId":44,"isAvailable":true,"downloadUrl":null}}"""),
                        (MirrorHost, "/curseforge/v1/mods/394468/files/6382651") => Json(HttpStatusCode.OK, $$"""
                            {"data":{"id":6382651,"modId":394468,"isAvailable":true,"fileLength":{{body.Length}},"fileName":"sodium.jar",
                            "downloadUrl":"https://{{cdnHost}}{{jarPath}}","hashes":[{"algo":1,"value":"{{sha}}"}]} }
                            """),
                        (cdnHost, jarPath) => Json(HttpStatusCode.ServiceUnavailable, "{}"),
                        (MirrorHost, jarPath) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) },
                        _ => throw new InvalidOperationException($"Unexpected request {request.RequestUri}")
                    });
                    var network = new NetworkRuntimeOptions { DownloadSource = source };
                    using var http = new HttpClient(new SakanaNetworkHandler(network, transport));
                    SakanaNetworkHandler.ApplyStandardUserAgent(http);
                    var pack = new CurseForgeModpackService(http, network);
                    var profile = new InstanceProfile(Guid.NewGuid(), "Mirror Pack", "1.21.1",
                        InstanceProfileState.Installing, DateTimeOffset.UtcNow, CurseForgePackPath: "source.zip");
                    var remaining = await pack.InstallAsync(profile, sourceRoot);
                    var installedJar = Path.Combine(sourceRoot, "instances", "Mirror Pack", "game", "mods", "sodium.jar");

                    if (source == DownloadSourcePreference.Official)
                    {
                        TestRunner.Assert(remaining.Select(file => file.FileId).SequenceEqual([6382651L, 9099256L, 7788L]) &&
                            transport.Requests.IsEmpty && !File.Exists(installedJar),
                            "The official setting must keep CurseForge files manual without accessing MCIM.");
                        continue;
                    }

                    TestRunner.Assert(remaining.Select(file => file.FileId).SequenceEqual([9099256L, 7788L]),
                        "Opted-out projects and unavailable download URLs both stay manual.");
                    TestRunner.Assert(File.ReadAllBytes(installedJar).SequenceEqual(body),
                        "The verified file should be committed to the instance.");
                    string[] expectedHosts = source == DownloadSourcePreference.Auto ? [cdnHost, MirrorHost] : [MirrorHost];
                    TestRunner.Assert(transport.Requests.Where(sent => sent.Uri.AbsolutePath == jarPath).Select(sent => sent.Uri.Host)
                            .SequenceEqual(expectedHosts),
                        "Auto must try the permitted official CDN before MCIM and BMCLAPI should prefer MCIM.");
                    TestRunner.Assert(transport.Requests.Where(sent => sent.Uri.Host == MirrorHost)
                            .All(sent => sent.UserAgent == $"Sakana/{SakanaNetworkHandler.UserAgentVersion}"),
                        "All MCIM requests should use its registered user agent.");
                    TestRunner.Assert(!transport.Requests.Any(sent => sent.Uri.AbsolutePath.EndsWith("/files/9099256", StringComparison.Ordinal)),
                        "A project that opts out must not issue a file lookup or request any bytes.");

                    unavailable = true;
                    try
                    {
                        await pack.InstallAsync(profile, sourceRoot);
                        throw new InvalidOperationException("A temporary MCIM failure was turned into a manual download");
                    }
                    catch (HttpRequestException exception) when (exception.InnerException is HttpRequestException { StatusCode: HttpStatusCode.ServiceUnavailable })
                    {
                        TestRunner.Assert(File.ReadAllBytes(installedJar).SequenceEqual(body), "The network failure removed a verified mod");
                    }
                }
            }
            finally
            {
                Directory.Delete(root, recursive: true);
            }
        });
    }

    private static HttpRequestOptionsKey<bool> MetadataOptInKey =>
        (HttpRequestOptionsKey<bool>)(typeof(SakanaNetworkHandler)
            .GetField("AllowMcimMetadataOptionKey", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)?
            .GetValue(null) ?? throw new InvalidOperationException("MCIM metadata opt-in key is missing."));

    private static HttpClient CreateClient(DownloadSourcePreference source, RecordingTransport transport)
    {
        var options = new NetworkRuntimeOptions
        {
            DownloadSource = source
        };
        var http = new HttpClient(new SakanaNetworkHandler(options, transport));
        SakanaNetworkHandler.ApplyStandardUserAgent(http);
        return http;
    }

    private static HttpRequestMessage GetOptedIn(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Options.Set(MetadataOptInKey, true);
        return request;
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body)
    {
        var response = new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        response.Headers.Date = DateTimeOffset.UtcNow;
        response.Headers.Age = TimeSpan.Zero;
        return response;
    }

    private sealed record RequestSnapshot(HttpMethod Method, Uri Uri, string UserAgent);

    private sealed class RecordingTransport(Func<HttpRequestMessage, HttpResponseMessage> createResponse) : HttpMessageHandler
    {
        public ConcurrentQueue<RequestSnapshot> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Requests.Enqueue(new RequestSnapshot(request.Method, request.RequestUri!, request.Headers.UserAgent.ToString()));
            var response = createResponse(request);
            response.RequestMessage = request;
            return Task.FromResult(response);
        }
    }
}
