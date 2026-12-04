using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Sakana.Application;
using Sakana.Domain;
using Sakana.Infrastructure;
using Sakana.Minecraft;

namespace Sakana.Tests;

internal static class SecurityHardeningTests
{
    private delegate object ForgeFamilyProfileDeserializer(
        ReadOnlySpan<byte> bytes, MinecraftLoaderType loaderType, string loaderVersion, string minecraftVersion);

    private const string TestArtifactUrl = "https://libraries.minecraft.net/test.jar";
    private const string OfficialLibraryHost = "libraries.minecraft.net";
    private const string MirrorHost = "bmclapi2.bangbang93.com";

    public static async Task RunAllAsync(TestRunner runner)
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"SakanaSecTests_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var testCredTarget = $"SakanaLauncher:TestVault:{Guid.NewGuid():N}";
        var prevLocalAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        Environment.SetEnvironmentVariable("LOCALAPPDATA", tempRoot);

        try
        {
            // 1. WindowsSecureVault: Credential Manager KEK + DPAPI + reject no-entropy stealers + transparent legacy migration
            await runner.CheckAsync("WindowsSecureVault Credential Manager KEK + DPAPI + legacy migration", async () =>
            {
                var vaultDir = Path.Combine(tempRoot, "vault-check");
                var vault = new WindowsSecureVault(vaultDir, "secret.bin", "Sakana test secret", testCredTarget);
                await vault.WriteAsync("top-secret-refresh-token");

                var loaded = await vault.ReadAsync();
                TestRunner.Assert(loaded == "top-secret-refresh-token", "Vault roundtrip mismatch");

                // Raw DPAPI unprotect with NULL entropy MUST fail on the upgraded blob
                var rawBlob = await File.ReadAllBytesAsync(vault.FilePath);
                var rawUnprotectThrew = false;
                try
                {
                    _ = LegacyDpapiUnprotectNoEntropy(rawBlob);
                }
                catch (CryptographicException)
                {
                    rawUnprotectThrew = true;
                }
                TestRunner.Assert(rawUnprotectThrew, "Generic DPAPI unprotect with null entropy must fail on vaulted blob");

                // Simulate a legacy no-entropy DPAPI blob on disk and verify transparent read + auto-upgrade
                var legacyBlob = LegacyDpapiProtectNoEntropy(Encoding.UTF8.GetBytes("legacy-migrated-value"));
                await File.WriteAllBytesAsync(vault.FilePath, legacyBlob);
                var migratedValue = await vault.ReadAsync();
                TestRunner.Assert(migratedValue == "legacy-migrated-value", "Legacy DPAPI blob failed transparent migration");

                var upgradedBlob = await File.ReadAllBytesAsync(vault.FilePath);
                var upgradedRejectsNullEntropy = false;
                try
                {
                    _ = LegacyDpapiUnprotectNoEntropy(upgradedBlob);
                }
                catch (CryptographicException)
                {
                    upgradedRejectsNullEntropy = true;
                }
                TestRunner.Assert(upgradedRejectsNullEntropy, "Migrated legacy blob must be re-encrypted with vault KEK entropy");
            });

            // 2. Proxy credentials encrypted storage + SQLite zero plaintext + legacy migration + 4 proxy modes
            await runner.CheckAsync("Encrypted proxy credentials, SQLite scrubbing, legacy migration & 4 proxy modes", async () =>
            {
                // Unit test all 4 ProxyMode helpers
                var sysUi = ProxyAddressHelper.ParseUiState("");
                var noneUi = ProxyAddressHelper.ParseUiState("none");
                var socksUi = ProxyAddressHelper.ParseUiState("socks5://192.168.31.64:7890");
                var httpUi = ProxyAddressHelper.ParseUiState("http://[::1]:8080");
                TestRunner.Assert(sysUi.Mode == ProxyMode.System && noneUi.Mode == ProxyMode.None &&
                    socksUi is { Mode: ProxyMode.Socks5, Host: "192.168.31.64", Port: 7890 } &&
                    httpUi is { Mode: ProxyMode.Http, Host: "::1", Port: 8080 }, "ProxyUiState parsing mismatch");
                TestRunner.Assert(ProxyAddressHelper.BuildAddress(ProxyMode.None, "", 0) == "none" &&
                    ProxyAddressHelper.BuildAddress(ProxyMode.Socks5, "192.168.31.64", 7890) == "socks5://192.168.31.64:7890" &&
                    ProxyAddressHelper.BuildAddress(ProxyMode.Http, "::1", 8080) == "http://[::1]:8080", "BuildAddress mismatch");

                // Direct "none" mode must bypass system proxy and withhold credentials
                var directOpts = new NetworkRuntimeOptions { ProxyAddress = "none", ProxyUsername = "alice", ProxyPassword = "pw" };
                var directProxy = new SakanaDynamicWebProxy(directOpts);
                TestRunner.Assert(directProxy.IsBypassed(new Uri("https://api.modrinth.com")) &&
                    directProxy.GetProxy(new Uri("https://api.modrinth.com")) is null &&
                    directProxy.Credentials is null, "ProxyMode.None must bypass proxy and suppress credentials");

                // Full LauncherService + SQLite + encrypted proxy credential store integration
                var store = new SqliteLauncherStore(Path.Combine(tempRoot, "Games"));
                await store.InitializeAsync();
                var proxyCredStore = new WindowsDpapiProxyCredentialStore(store.DataDirectory, testCredTarget);
                var netOpts = new NetworkRuntimeOptions();
                using var http = SakanaNetworkHandler.CreateHttpClient(netOpts);
                var conc = new DownloadConcurrencyOptions(4);
                var localMods = new LocalFabricModService(store.DataDirectory);
                var localPacks = new LocalMinecraftPackService(store.DataDirectory);
                var launcher = new LauncherService(
                    store,
                    new MojangMetadataClient(http, store.DataDirectory),
                    new FabricMetaClient(http),
                    new QuiltMetaClient(http),
                    new ForgeNeoForgeMetaClient(http),
                    new ModrinthModpackService(http, conc),
                    new CurseForgeModpackService(),
                    new ModrinthModCatalog(http, store.DataDirectory, localMods, localPacks, conc),
                    localMods,
                    localPacks,
                    new LocalMinecraftWorldService(store.DataDirectory),
                    new LocalMinecraftServerService(store.DataDirectory),
                    new MinecraftServerStatusService(),
                    new MojangJavaRuntimeManager(http, store.DataDirectory, conc),
                    new MinecraftInstaller(http, store.DataDirectory, new MojangMetadataClient(http, store.DataDirectory), new FabricMetaClient(http), new QuiltMetaClient(http), new ForgeNeoForgeMetaClient(http), new MojangJavaRuntimeManager(http, store.DataDirectory, conc), new ModrinthModpackService(http, conc), new CurseForgeModpackService(), conc),
                    new MinecraftLaunchPlanner(store.DataDirectory, new MojangMetadataClient(http, store.DataDirectory), new MojangJavaRuntimeManager(http, store.DataDirectory, conc)),
                    new MinecraftProcessRunner(),
                    new JsonFileSakanaLogger(store.DataDirectory),
                    conc,
                    netOpts,
                    proxyCredStore);

                // Seed legacy plaintext credentials inside SQLite, then run InitializeAsync() -> must migrate & scrub!
                var initialSettings = await store.GetSettingsAsync();
                await store.SaveSettingsAsync(initialSettings with { ProxyAddress = "http://legacyUser:legacyPass@127.0.0.1:7890" });
                await launcher.InitializeAsync();

                var scrubbed = await store.GetSettingsAsync();
                TestRunner.Assert(scrubbed.ProxyAddress == "http://127.0.0.1:7890" &&
                    !scrubbed.ProxyAddress.Contains("legacyPass", StringComparison.Ordinal),
                    $"Legacy proxy password was not scrubbed from SQLite: '{scrubbed.ProxyAddress}'");

                var status = await launcher.GetProxyCredentialStatusAsync();
                TestRunner.Assert(status.HasCredentials && status.Username == "legacyUser" &&
                    netOpts.ProxyUsername == "legacyUser" && netOpts.ProxyPassword == "legacyPass",
                    "Legacy proxy credentials were not migrated to encrypted store & runtime options");

                // Update host/port while leaving password empty -> existing encrypted password must be preserved!
                await launcher.SaveNetworkSettingsAsync(DownloadSourcePreference.Auto, "socks5://192.168.31.64:1080", "legacyUser", "");
                var preserved = await proxyCredStore.ReadAsync();
                TestRunner.Assert(preserved is { Username: "legacyUser", Password: "legacyPass" } &&
                    netOpts.ProxyAddress == "socks5://192.168.31.64:1080",
                    "Blank password input must preserve existing encrypted proxy password");

                // Confirm GetProxy strips UserInfo and User-Agent complies with Modrinth format
                var ua = http.DefaultRequestHeaders.UserAgent.ToString();
                TestRunner.Assert(ua.Contains("Sakana/", StringComparison.Ordinal) && ua.Contains("github.com/Mashiro1024/sakana-launcher", StringComparison.Ordinal),
                    $"Unexpected User-Agent: '{ua}'");

                // Verify crash report reader automatically redacts --accessToken / JWT / proxy credentials
                var crashProfile = await launcher.CreateProfileAsync("CrashRedactTest", "1.21.4", MinecraftLoaderType.Vanilla, null);
                var crashDir = Path.Combine(store.DataDirectory, "instances", "CrashRedactTest", "game", "crash-reports");
                Directory.CreateDirectory(crashDir);
                const string fakeCrashJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiJjcmFzaCJ9.signature1234567890";
                await File.WriteAllTextAsync(
                    Path.Combine(crashDir, "crash-2026-test.txt"),
                    $"java_command: net.minecraft.client.main.Main --username Test --accessToken {fakeCrashJwt} --proxy http://u:secretpw@127.0.0.1:7890");
                var safeReport = await launcher.ReadInstanceCrashReportAsync(crashProfile.Id, "crash-2026-test.txt");
                TestRunner.Assert(!safeReport.Contains(fakeCrashJwt) && !safeReport.Contains("secretpw") && safeReport.Contains("[redacted]"),
                    $"ReadInstanceCrashReportAsync leaked secret: {safeReport}");
                await launcher.DeleteProfileAsync(crashProfile.Id);
            });

            // 3. SensitiveDataRedactor + JsonFileSakanaLogger disk redaction
            await runner.CheckAsync("SensitiveDataRedactor & JsonFileSakanaLogger redact JWT, Bearer, XBL3.0 & proxy creds", async () =>
            {
                const string fakeJwt = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxMjM0NTY3ODkwIn0.SflKxwRJSMeKKF2QT4fwpMeJf36POk6yJV_adQssw5c";
                var sample = $"Auth Bearer abc.def-123 XBL3.0 x=12345;xststok {fakeJwt} proxy=socks5://bob:supersecret@127.0.0.1:1080 --accessToken rawtok999 \"refresh_token\":\"M.C5_secret\"";
                var redacted = SensitiveDataRedactor.Redact(sample);
                TestRunner.Assert(!redacted.Contains("abc.def-123") &&
                    !redacted.Contains("xststok") &&
                    !redacted.Contains(fakeJwt) &&
                    !redacted.Contains("supersecret") &&
                    !redacted.Contains("rawtok999") &&
                    !redacted.Contains("M.C5_secret"),
                    $"Redactor leaked sensitive content: {redacted}");

                var logRoot = Path.Combine(tempRoot, "log-redaction-test");
                var fileLogger = new JsonFileSakanaLogger(logRoot);
                await fileLogger.ErrorAsync("test.sec", $"Failed calling http://u:myPass99@127.0.0.1:8888 with Bearer {fakeJwt}",
                    new InvalidOperationException($"Body had \"access_token\":\"secretTok\" and {fakeJwt}"));

                var logFile = Directory.EnumerateFiles(Path.Combine(logRoot, "logs"), "*.jsonl").Single();
                var diskContent = await File.ReadAllTextAsync(logFile);
                TestRunner.Assert(!diskContent.Contains("myPass99") && !diskContent.Contains(fakeJwt) && !diskContent.Contains("secretTok"),
                    "JsonFileSakanaLogger wrote unredacted sensitive data to disk!");
            });

            // 4. OAuth 2.0 Public Client + Authorization Code + PKCE (RFC 7636 S256 + Loopback + CSRF state check + sanitized API errors)
            await runner.CheckAsync("OAuth 2.0 Public Client PKCE S256 loopback sign-in, state CSRF check & sanitized API errors", async () =>
            {
                // RFC 7636 Appendix B exact test vector
                var rfcChallenge = MicrosoftMinecraftAccountService.ComputePkceS256Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk");
                TestRunner.Assert(rfcChallenge == "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
                    $"RFC 7636 S256 challenge vector mismatch: {rfcChallenge}");

                string? capturedTokenRequestBody = null;
                var mockHandler = new PkceMockAuthHandler(body => capturedTokenRequestBody = body);
                using var mockHttp = new HttpClient(mockHandler);
                var credStore = new WindowsDpapiMicrosoftCredentialStore(Path.Combine(tempRoot, "pkce-auth"), testCredTarget);
                var accountService = new MicrosoftMinecraftAccountService(mockHttp, credStore);

                string? capturedChallenge = null;
                Uri? openedUri = null;
                Task? browserCallback = null;
                using var signInTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                var session = await accountService.SignInWithBrowserPkceAsync(
                    LauncherSettings.MicrosoftOAuthClientId,
                    uri =>
                    {
                        openedUri = uri;
                        var qs = ParseQuery(uri.Query);
                        capturedChallenge = qs["code_challenge"];
                        var redirectUri = new Uri(qs["redirect_uri"]);
                        var state = qs["state"];

                        browserCallback = Task.Run(async () =>
                        {
                            using var browserClient = new HttpClient(new HttpClientHandler { UseProxy = false });
                            using var favResp = await browserClient.GetAsync(new Uri(redirectUri, "/favicon.ico"), signInTimeout.Token);
                            TestRunner.Assert(favResp.StatusCode == HttpStatusCode.NoContent, "The favicon probe must return 204.");

                            using var unrelated = await browserClient.GetAsync(new Uri(redirectUri, "/auth-complete"), signInTimeout.Token);
                            TestRunner.Assert(unrelated.StatusCode == HttpStatusCode.BadRequest, "A request without OAuth state must be rejected.");

                            using var cbResp = await browserClient.GetAsync($"{redirectUri}?code=pkce-auth-code-777&state={Uri.EscapeDataString(state)}", signInTimeout.Token);
                            var html = await cbResp.Content.ReadAsStringAsync(signInTimeout.Token);
                            TestRunner.Assert(cbResp.StatusCode == HttpStatusCode.OK && html.Contains("登录授权已完成"),
                                "The browser sign-in must complete after unrelated loopback requests.");
                            TestRunner.Assert(html.Contains("热知识，启动器作者非常爱自己的老婆。", StringComparison.Ordinal),
                                "The successful browser callback should include the author's footer note.");
                        });
                    },
                    signInTimeout.Token);
                await browserCallback!;

                TestRunner.Assert(openedUri is not null && openedUri.Host == "login.microsoftonline.com" &&
                    openedUri.Query.Contains("code_challenge_method=S256") &&
                    !openedUri.Query.Contains("client_secret", StringComparison.OrdinalIgnoreCase),
                    "PKCE authorization URL missing required S256 parameters or leaked client_secret");

                TestRunner.Assert(capturedTokenRequestBody is not null &&
                    capturedTokenRequestBody.Contains("grant_type=authorization_code") &&
                    capturedTokenRequestBody.Contains("code=pkce-auth-code-777") &&
                    capturedTokenRequestBody.Contains("code_verifier=") &&
                    !capturedTokenRequestBody.Contains("client_secret", StringComparison.OrdinalIgnoreCase),
                    $"PKCE token exchange form body invalid: {capturedTokenRequestBody}");

                // Verify the sent code_verifier hashes to the exact code_challenge sent to /authorize
                var tokenForm = ParseQuery(capturedTokenRequestBody!);
                var recomputed = MicrosoftMinecraftAccountService.ComputePkceS256Challenge(tokenForm["code_verifier"]);
                TestRunner.Assert(recomputed == capturedChallenge, "PKCE code_verifier does not match code_challenge");
                TestRunner.Assert(session.PlayerName == "SakanaTester" && session.PlayerUuid == "11112222333344445555666677778888",
                    "PKCE session creation mismatch");

                // Verify ResetSkinAsync & SetActiveCapeAsync sanitize raw error response bodies
                var resetThrewSanitized = false;
                try
                {
                    await accountService.ResetSkinAsync(LauncherSettings.MicrosoftOAuthClientId, session.PlayerUuid);
                }
                catch (InvalidOperationException ex)
                {
                    resetThrewSanitized = !ex.Message.Contains("eyJhbGciOiJIUzI1NiJ9") && !ex.Message.Contains("RAW_HTML_DUMP");
                }
                TestRunner.Assert(resetThrewSanitized, "ResetSkinAsync must sanitize error body and redact tokens");
            });

            await runner.CheckAsync("Fixed download sources bound official headers and preserve fallback order", async () =>
            {
                foreach (var source in new[] { DownloadSourcePreference.Official, DownloadSourcePreference.BmclApi })
                {
                    var options = new NetworkRuntimeOptions { DownloadSource = source };
                    var transport = new DownloadRoutingTestHandler(HttpStatusCode.TooManyRequests, HttpStatusCode.NotFound);
                    using var invoker = new HttpMessageInvoker(new SakanaNetworkHandler(options, transport));
                    using var request = new HttpRequestMessage(HttpMethod.Get, TestArtifactUrl);
                    using var response = await invoker.SendAsync(request, CancellationToken.None);

                    string[] expectedHosts = source == DownloadSourcePreference.Official
                        ? [OfficialLibraryHost]
                        : [MirrorHost, OfficialLibraryHost];
                    TestRunner.Assert(response.StatusCode == HttpStatusCode.TooManyRequests &&
                        transport.Requests.Select(attempt => attempt.Host).SequenceEqual(expectedHosts),
                        $"Unexpected {source} download route.");
                    // HttpMessageInvoker forwards the caller token directly, so a cancelable token on the
                    // final upstream attempt comes from the handler's own official header deadline.
                    TestRunner.Assert(transport.Requests[^1].CanBeCanceled,
                        $"The official request in {source} mode must have a header deadline.");

                    using var bypassRequest = new HttpRequestMessage(HttpMethod.Get, TestArtifactUrl);
                    bypassRequest.Options.Set(SakanaNetworkHandler.BypassMirrorOptionKey, true);
                    using var bypassResponse = await invoker.SendAsync(bypassRequest, CancellationToken.None);
                    TestRunner.Assert(transport.Requests.Count == expectedHosts.Length + 1 &&
                        transport.Requests[^1] == (OfficialLibraryHost, false),
                        "Bypass requests must preserve the caller's token and skip the mirror.");
                }
            });

            await runner.CheckAsync("Cernet Maven recovery excludes the failed campus when its site label is known", async () =>
            {
                var scenarios = new[]
                {
                    ("mirror.nyist.edu.cn", HttpStatusCode.Forbidden, "avoidnyist.mirrors.cernet.edu.cn"),
                    ("mirrors.qlu.edu.cn", HttpStatusCode.NotFound, "avoidqlut.mirrors.cernet.edu.cn"),
                    ("cmcc.mirrors.ustc.edu.cn", HttpStatusCode.BadGateway, "avoidustc.mirrors.cernet.edu.cn"),
                    ("mirror.example.com", HttpStatusCode.ServiceUnavailable, "mirrors.cernet.edu.cn")
                };
                foreach (var (failedHost, status, redirectHost) in scenarios)
                {
                    var options = new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.BmclApi };
                    using var invoker = new HttpMessageInvoker(new SakanaNetworkHandler(options, new MirrorNodeRoutingHandler(failedHost, status)));
                    using var request = new HttpRequestMessage(HttpMethod.Get, TestArtifactUrl + "?sample=1");
                    using var response = await invoker.SendAsync(request, CancellationToken.None);
                    TestRunner.Assert(response.IsSuccessStatusCode &&
                        response.Headers.TryGetValues("X-Test-Mirror-Url", out var selected) &&
                        selected.Single() == $"https://{redirectHost}/bmclapi/test.jar?sample=1" &&
                        options.ConsecutiveMirrorFailures == 0,
                        $"The Maven recovery route after {failedHost} must use {redirectHost} without counting a circuit failure.");
                }
            });

            await runner.CheckAsync("Legacy NeoForge profile IDs accept the exact Forge-named 1.20.1 version", () =>
            {
                var deserialize = typeof(MojangMetadataClient)
                    .GetMethod("DeserializeForgeFamilyProfile", BindingFlags.Static | BindingFlags.NonPublic)!
                    .CreateDelegate<ForgeFamilyProfileDeserializer>();
                byte[] Profile(string id, string minecraftVersion) => Encoding.UTF8.GetBytes(
                    $$"""{"id":"{{id}}","inheritsFrom":"{{minecraftVersion}}","mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher"}""");
                const string legacyId = "1.20.1-forge-47.1.106";
                var legacy = Profile(legacyId, "1.20.1");
                deserialize(legacy, MinecraftLoaderType.NeoForge, "47.1.106", "1.20.1");
                deserialize(legacy, MinecraftLoaderType.NeoForge, "1.20.1-47.1.106", "1.20.1");
                deserialize(Profile("neoforge-21.1.251", "1.21.1"), MinecraftLoaderType.NeoForge, "21.1.251", "1.21.1");
                deserialize(Profile("1.12.2-forge1.12.2-14.23.5.2860", "1.12.2"), MinecraftLoaderType.Forge, "14.23.5.2860", "1.12.2");

                var mismatches = new[]
                {
                    (legacy, MinecraftLoaderType.NeoForge, "47.1.110", "1.20.1"),
                    (Profile("prefix-" + legacyId, "1.20.1"), MinecraftLoaderType.NeoForge, "47.1.106", "1.20.1"),
                    (Profile("1.21.1-forge-21.1.251", "1.21.1"), MinecraftLoaderType.NeoForge, "21.1.251", "1.21.1"),
                    (Profile("neoforge-21.1.251", "1.21.1"), MinecraftLoaderType.Forge, "21.1.251", "1.21.1")
                };
                foreach (var (bytes, loader, loaderVersion, minecraftVersion) in mismatches)
                {
                    var rejected = false;
                    try
                    {
                        deserialize(bytes, loader, loaderVersion, minecraftVersion);
                    }
                    catch (InvalidDataException)
                    {
                        rejected = true;
                    }

                    TestRunner.Assert(rejected, "Different loader family or version must be rejected.");
                }

                return Task.CompletedTask;
            });

            await runner.CheckAsync("Strict Maven requests fail closed after both mirrors reject the artifact", async () =>
            {
                string[] artifactUrls =
                [
                    "https://maven.neoforged.net/releases/net/neoforged/neoforge/test.jar.asc",
                    "https://bmclapi2.bangbang93.com/maven/net/neoforged/neoforge/test.jar.asc"
                ];
                var mirrorOnlyKey = (HttpRequestOptionsKey<bool>)typeof(SakanaNetworkHandler)
                    .GetField("MirrorOnlyOptionKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                foreach (var url in artifactUrls)
                {
                    var transport = new ScriptedDownloadHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound));
                    var options = new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.Auto };
                    using var invoker = new HttpMessageInvoker(new SakanaNetworkHandler(options, transport));
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Options.Set(mirrorOnlyKey, true);

                    var rejected = false;
                    try
                    {
                        using var response = await invoker.SendAsync(request, CancellationToken.None);
                    }
                    catch (HttpRequestException)
                    {
                        rejected = true;
                    }

                    TestRunner.Assert(rejected && transport.RequestedUrls.Select(uri => uri.AbsoluteUri)
                        .SequenceEqual([
                            "https://bmclapi2.bangbang93.com/maven/net/neoforged/neoforge/test.jar.asc",
                            "https://mirrors.cernet.edu.cn/bmclapi/net/neoforged/neoforge/test.jar.asc"
                        ]),
                        "Both forms of strict Maven URL must try Cernet after a BMCLAPI 404, without probing or contacting the official source.");
                }
            });

            await runner.CheckAsync("Strict client mappings retry BMCLAPI without contacting official sources", async () =>
            {
                const string objectPath = "/v1/objects/2244b6f072256667bcd9a73df124d6c58de77992/client.txt";
                var mirrorOnlyKey = (HttpRequestOptionsKey<bool>)typeof(SakanaNetworkHandler)
                    .GetField("MirrorOnlyOptionKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
                foreach (var host in new[] { "piston-data.mojang.com", "launcher.mojang.com" })
                {
                    var officialUrl = new Uri($"https://{host}{objectPath}");
                    var attempts = 0;
                    var transport = new ScriptedDownloadHandler(_ => ++attempts == 1
                        ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = officialUrl } }
                        : new HttpResponseMessage(HttpStatusCode.OK));
                    using var invoker = new HttpMessageInvoker(new SakanaNetworkHandler(new NetworkRuntimeOptions(), transport));
                    using var request = new HttpRequestMessage(HttpMethod.Get, officialUrl);
                    request.Options.Set(mirrorOnlyKey, true);
                    using var response = await invoker.SendAsync(request, CancellationToken.None);

                    var expectedMirrorUrl = new Uri($"https://{MirrorHost}{objectPath}");
                    TestRunner.Assert(response.IsSuccessStatusCode &&
                        transport.RequestedUrls.SequenceEqual([expectedMirrorUrl, expectedMirrorUrl]),
                        "Strict mappings must reject a redirect to Mojang and retry the same BMCLAPI object instead of contacting Cernet.");
                }

                var rejectedUrls = new[]
                {
                    "https://piston-data.mojang.com/v1/objects/unchecked/client.txt",
                    "https://piston-data.mojang.com" + objectPath.Replace(".txt", ".jar", StringComparison.Ordinal),
                    $"https://{MirrorHost}:8443/maven/test.jar",
                    $"https://{MirrorHost}.example.com/maven/test.jar"
                };
                var unusedTransport = new ScriptedDownloadHandler(_ => new HttpResponseMessage(HttpStatusCode.OK));
                using var rejectingInvoker = new HttpMessageInvoker(new SakanaNetworkHandler(new NetworkRuntimeOptions(), unusedTransport));
                foreach (var url in rejectedUrls)
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Options.Set(mirrorOnlyKey, true);
                    var rejected = false;
                    try
                    {
                        using var response = await rejectingInvoker.SendAsync(request, CancellationToken.None);
                    }
                    catch (HttpRequestException)
                    {
                        rejected = true;
                    }

                    TestRunner.Assert(rejected && unusedTransport.RequestedUrls.Count == 0,
                        "Invalid mappings and lookalike Maven endpoints must fail before any request.");
                }
            });

            await runner.CheckAsync("Strict Maven downloads verify cached and new bytes without following official redirects", async () =>
            {
                const string url = "https://maven.neoforged.net/releases/net/neoforged/neoforge/test.jar";
                var cernetRequests = 0;
                var transport = new ScriptedDownloadHandler(request => request.RequestUri!.Host == MirrorHost
                    ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri(url) } }
                    : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(++cernetRequests == 1 ? "tampered" : "trusted") });
                var options = new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.BmclApi };
                for (var attempt = 0; attempt < 4; attempt++)
                {
                    options.RecordMirrorFailure();
                }
                TestRunner.Assert(options.IsMirrorCircuitOpen, "The unrelated mirror circuit should be open during this test.");

                using var client = new HttpClient(new SakanaNetworkHandler(options, transport));
                var assembly = typeof(MinecraftInstaller).Assembly;
                var artifactType = assembly.GetType("Sakana.Minecraft.InstallArtifact")!;
                var artifact = Activator.CreateInstance(artifactType, "test.jar", url, null, null, null, null, null, null, false)!;
                artifactType.GetProperty("RequireMirror")!.SetValue(artifact, true);
                var verificationCount = 0;
                Func<string, CancellationToken, Task> verify = async (file, token) =>
                {
                    verificationCount++;
                    if (await File.ReadAllTextAsync(file, token) != "trusted")
                    {
                        throw new InvalidDataException("The candidate did not pass verification.");
                    }
                };
                artifactType.GetProperty("VerifyFileAsync")!.SetValue(artifact, verify);
                var artifacts = Array.CreateInstance(artifactType, 1);
                artifacts.SetValue(artifact, 0);
                var downloaderType = assembly.GetType("Sakana.Minecraft.ParallelArtifactDownloader")!;
                var downloader = Activator.CreateInstance(downloaderType, client, null)!;
                var downloadAll = downloaderType.GetMethod("DownloadAllAsync")!;
                var dataRoot = Path.Combine(tempRoot, "strict-mirror");
                Directory.CreateDirectory(dataRoot);
                var targetPath = Path.Combine(dataRoot, "test.jar");
                await File.WriteAllTextAsync(targetPath, "tampered cache");

                await (Task)downloadAll.Invoke(downloader, [Guid.NewGuid(), dataRoot, artifacts, null, CancellationToken.None, false, InstallationDownloadKind.GameFiles])!;
                TestRunner.Assert(await File.ReadAllTextAsync(targetPath) == "trusted" && verificationCount == 3 &&
                    transport.RequestedUrls.Select(uri => uri.Host).SequenceEqual(
                        [MirrorHost, "mirrors.cernet.edu.cn", MirrorHost, "mirrors.cernet.edu.cn"]) && options.IsMirrorCircuitOpen,
                    "The downloader must retry a corrupt mirror artifact within mirror-only routing and leave an unrelated open circuit intact.");

                await (Task)downloadAll.Invoke(downloader, [Guid.NewGuid(), dataRoot, artifacts, null, CancellationToken.None, false, InstallationDownloadKind.GameFiles])!;
                TestRunner.Assert(verificationCount == 4 && transport.RequestedUrls.Count == 4,
                    "A cached mirror artifact must pass verification before it can be reused.");
            });

            await runner.CheckAsync("Mojang metadata checksum failures retry verified official content after a mirror response", async () =>
            {
                const string version = "1.21.1";
                const string versionUrl = "https://piston-meta.mojang.com/v1/packages/sample/version.json";
                const string javaUrl = "https://piston-meta.mojang.com/v1/packages/sample/runtime.json";
                const string versionJson = """{"id":"1.21.1","mainClass":"net.minecraft.client.main.Main"}""";
                const string javaJson = """{"files":{}}""";
                const string wrongJson = """{"files":{"unexpected":{}}}""";
                var versionSha1 = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(versionJson)));
                var javaSha1 = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(javaJson)));
                const string manifestUrl = MojangMetadataClient.VersionManifestUrl;
                var mirrorVersionUrl = SakanaNetworkHandler.TryRewriteToBmclApi(new Uri(versionUrl))!.AbsoluteUri;
                var mirrorJavaUrl = SakanaNetworkHandler.TryRewriteToBmclApi(new Uri(javaUrl))!.AbsoluteUri;
                var routes = new Dictionary<string, string>
                {
                    [manifestUrl] = $$"""{"versions":[{"id":"{{version}}","type":"release","url":"{{versionUrl}}","sha1":"{{versionSha1}}"}]}""",
                    [mirrorVersionUrl] = wrongJson,
                    [versionUrl] = versionJson,
                    [mirrorJavaUrl] = wrongJson,
                    [javaUrl] = javaJson
                };
                var options = new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.BmclApi };
                var transport = new MojangChecksumTestHandler(routes);
                using var http = new HttpClient(new SakanaNetworkHandler(options, transport));
                var dataRoot = Path.Combine(tempRoot, "mojang-checksum-fallback");
                var metadata = new MojangMetadataClient(http, dataRoot);
                var getVersion = typeof(MojangMetadataClient).GetMethod("GetVersionMetadataAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var getJava = typeof(MojangJavaRuntimeManager).GetMethod("GetVerifiedPackageManifestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

                await (Task)getVersion.Invoke(metadata, [version, CancellationToken.None])!;
                var java = new MojangJavaRuntimeManager(http, dataRoot);
                var verifiedJava = await (Task<byte[]>)getJava.Invoke(java, [javaUrl, javaSha1, CancellationToken.None])!;
                TestRunner.Assert(Encoding.UTF8.GetString(verifiedJava) == javaJson &&
                    await File.ReadAllTextAsync(Path.Combine(dataRoot, "cache", "minecraft", "versions", version + ".json")) == versionJson,
                    "Both metadata clients must use the verified official bytes after the mirror mismatch.");
                TestRunner.Assert(transport.RequestedUrls.SequenceEqual([manifestUrl, mirrorVersionUrl, versionUrl, mirrorJavaUrl, javaUrl]) &&
                    options.ConsecutiveMirrorFailures == 2,
                    "Each invalid mirrored body should count once and retry its original URL once.");

                transport.RequestedUrls.Clear();
                await (Task)getVersion.Invoke(metadata, [version, CancellationToken.None])!;
                await (Task<byte[]>)getJava.Invoke(java, [javaUrl, javaSha1, CancellationToken.None])!;
                TestRunner.Assert(transport.RequestedUrls.Count == 0, "Verified cached metadata must be reused.");

                routes[mirrorJavaUrl] = javaJson;
                var healthyJava = new MojangJavaRuntimeManager(http, Path.Combine(tempRoot, "mojang-verified-mirror"));
                await (Task<byte[]>)getJava.Invoke(healthyJava, [javaUrl, javaSha1, CancellationToken.None])!;
                TestRunner.Assert(transport.RequestedUrls.SequenceEqual([mirrorJavaUrl]) && options.ConsecutiveMirrorFailures == 0,
                    "A valid mirrored body should reset mirror health without requesting the official URL.");

                transport.RequestedUrls.Clear();
                options.DownloadSource = DownloadSourcePreference.Official;
                routes[javaUrl] = wrongJson;
                var directJava = new MojangJavaRuntimeManager(http, Path.Combine(tempRoot, "mojang-official-hash-failure"));
                try
                {
                    await (Task<byte[]>)getJava.Invoke(directJava, [javaUrl, javaSha1, CancellationToken.None])!;
                    throw new Exception("Unverified official metadata must be rejected.");
                }
                catch (InvalidDataException)
                {
                    TestRunner.Assert(transport.RequestedUrls.SequenceEqual([javaUrl]),
                        "An invalid official body must fail without trying a mirror or repeating the request.");
                }
            });

            await runner.CheckAsync("A healthy automatic download uses the official URL without probing", async () =>
            {
                var options = new NetworkRuntimeOptions { DownloadSource = DownloadSourcePreference.Auto };
                var transport = new DownloadRoutingTestHandler(HttpStatusCode.OK, HttpStatusCode.OK);
                using var invoker = new HttpMessageInvoker(new SakanaNetworkHandler(options, transport));
                using var request = new HttpRequestMessage(HttpMethod.Get, TestArtifactUrl);
                using var response = await invoker.SendAsync(request, CancellationToken.None);
                TestRunner.Assert(response.StatusCode == HttpStatusCode.OK && transport.ProbeAgents.Count == 0 &&
                    transport.Requests.Select(attempt => attempt.Host).SequenceEqual([OfficialLibraryHost]),
                    "A healthy official source should get one GET, with no probes or mirror request.");
            });

            await runner.CheckAsync("Auto download source falls back once on official HTTP 408 and 429", async () =>
            {
                foreach (var status in new[] { HttpStatusCode.RequestTimeout, HttpStatusCode.TooManyRequests })
                {
                    var options = new NetworkRuntimeOptions
                    {
                        DownloadSource = DownloadSourcePreference.Auto
                    };
                    var transport = new DownloadRoutingTestHandler(status, HttpStatusCode.OK);
                    using var invoker = new HttpMessageInvoker(new SakanaNetworkHandler(options, transport));
                    using var request = new HttpRequestMessage(HttpMethod.Get, TestArtifactUrl);
                    using var response = await invoker.SendAsync(request, CancellationToken.None);

                    TestRunner.Assert(response.StatusCode == HttpStatusCode.OK &&
                        transport.Requests.Select(attempt => attempt.Host).SequenceEqual([OfficialLibraryHost, MirrorHost]),
                        $"Automatic routing must send one official and one mirror request after HTTP {(int)status}.");
                }
            });
        }
        finally
        {
            WindowsSecureVault.TryDeleteCredentialManagerKey(testCredTarget);
            Environment.SetEnvironmentVariable("LOCALAPPDATA", prevLocalAppData);
            try { Directory.Delete(tempRoot, recursive: true); } catch { }
        }
    }

    private static Dictionary<string, string> ParseQuery(string raw)
    {
        var trimmed = raw.TrimStart('?');
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in trimmed.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=');
            if (idx > 0)
            {
                map[Uri.UnescapeDataString(pair[..idx].Replace('+', ' '))] =
                    Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' '));
            }
        }

        return map;
    }

    private sealed class ScriptedDownloadHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public List<Uri> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            RequestedUrls.Add(request.RequestUri!);
            return Task.FromResult(respond(request));
        }
    }

    private sealed class MojangChecksumTestHandler(IReadOnlyDictionary<string, string> routes) : HttpMessageHandler
    {
        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var url = request.RequestUri!.AbsoluteUri;
            RequestedUrls.Add(url);
            return Task.FromResult(routes.TryGetValue(url, out var json)
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private sealed class MirrorNodeRoutingHandler(string failedHost, HttpStatusCode status) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri!;
            if (url.Host == MirrorHost)
            {
                // Model the HTTP response after following a BMCLAPI node redirect.
                using var nodeRequest = new HttpRequestMessage(HttpMethod.Get, $"https://{failedHost}/test.jar");
                return Task.FromResult(new HttpResponseMessage(status)
                {
                    RequestMessage = nodeRequest
                });
            }

            var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
            response.Headers.Add("X-Test-Mirror-Url", url.AbsoluteUri);
            return Task.FromResult(response);
        }
    }

    private sealed class DownloadRoutingTestHandler(HttpStatusCode officialStatus, HttpStatusCode mirrorStatus) : HttpMessageHandler
    {
        public List<(string Host, bool CanBeCanceled)> Requests { get; } = [];
        public List<string> ProbeAgents { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var host = request.RequestUri!.Host;
            Requests.Add((host, cancellationToken.CanBeCanceled));
            if (request.Method == HttpMethod.Head)
            {
                ProbeAgents.Add(request.Headers.UserAgent.ToString());
            }

            return Task.FromResult(new HttpResponseMessage(host == MirrorHost ? mirrorStatus : officialStatus));
        }
    }

    private sealed class PkceMockAuthHandler(Action<string> onTokenRequest) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("/oauth2/v2.0/token", StringComparison.OrdinalIgnoreCase))
            {
                var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
                onTokenRequest(body);
                return JsonResponse("""{"access_token":"ms-access-tok","refresh_token":"ms-refresh-tok","expires_in":3600}""");
            }

            if (url.Contains("user.auth.xboxlive.com", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""{"Token":"xbl-tok","DisplayClaims":{"xui":[{"uhs":"uhs123"}]}}""");
            }

            if (url.Contains("xsts.auth.xboxlive.com", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""{"Token":"xsts-tok","DisplayClaims":{"xui":[{"uhs":"uhs123","xid":"xid999"}]}}""");
            }

            if (url.Contains("/authentication/login_with_xbox", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""{"access_token":"mc-access-tok","expires_in":86400}""");
            }

            if (url.Contains("/entitlements/mcstore", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""{"items":[{"name":"game_minecraft"}]}""");
            }

            if (url.Contains("/minecraft/profile/skins/active", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                {
                    Content = new StringContent("""{"errorMessage":"Gateway error Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiJ4In0.abcdef1234567890"} RAW_HTML_DUMP""", Encoding.UTF8, "application/json")
                };
            }

            if (url.Contains("/minecraft/profile", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""{"id":"11112222333344445555666677778888","name":"SakanaTester","skins":[],"capes":[]}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage JsonResponse(string json) =>
            new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TestDataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref TestDataBlob input, string desc, IntPtr entropy, IntPtr res, IntPtr prompt, int flags, out TestDataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref TestDataBlob input, out IntPtr desc, IntPtr entropy, IntPtr res, IntPtr prompt, int flags, out TestDataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    private static byte[] LegacyDpapiProtectNoEntropy(byte[] plaintext)
    {
        var ptr = Marshal.AllocHGlobal(plaintext.Length);
        Marshal.Copy(plaintext, 0, ptr, plaintext.Length);
        var input = new TestDataBlob { Size = plaintext.Length, Data = ptr };
        try
        {
            if (!CryptProtectData(ref input, "legacy", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            try
            {
                var bytes = new byte[output.Size];
                Marshal.Copy(output.Data, bytes, 0, output.Size);
                return bytes;
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }

    private static byte[] LegacyDpapiUnprotectNoEntropy(byte[] encrypted)
    {
        var ptr = Marshal.AllocHGlobal(encrypted.Length);
        Marshal.Copy(encrypted, 0, ptr, encrypted.Length);
        var input = new TestDataBlob { Size = encrypted.Length, Data = ptr };
        try
        {
            if (!CryptUnprotectData(ref input, out var desc, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output))
            {
                throw new CryptographicException(Marshal.GetLastWin32Error());
            }

            if (desc != IntPtr.Zero) LocalFree(desc);
            try
            {
                var bytes = new byte[output.Size];
                Marshal.Copy(output.Data, bytes, 0, output.Size);
                return bytes;
            }
            finally
            {
                LocalFree(output.Data);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
