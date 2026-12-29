using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Npgsql;
using Paqueteria.IntegrationTests.Driver;
using Paqueteria.IntegrationTests.Realtime;
using Paqueteria.IntegrationTests.Security;

namespace Paqueteria.IntegrationTests.Tracking;

[Collection(PublicTrackingPwaCollection.Name)]
public sealed class PublicTrackingPwaPlaywrightTests(
    PostgreSqlSecurityWebApplicationFactory database)
{
    private const string PreviousDayTimestamp = "2026-01-01T06:30:00.000Z";
    private const string WindowEndTimestamp = "2026-01-01T07:15:00.000Z";

    /// <summary>
    /// TRK-PRIVACY-NOTICE-LINK-2026-12-24: the owner-set privacy notice address, given to <c>next start</c> as the
    /// pilot's web container gets it. The <c>.test</c> TLD never resolves and the test never follows the link.
    /// </summary>
    private const string PrivacyNoticeUrl = "https://avisos.synthetic.test/aviso-de-privacidad";

    /// <summary>X41: a second synthetic link, the canonical Base64URL of the bytes 33 to 64, seeded by this class.</summary>
    private static readonly string SecondTrackingToken = SyntheticTrackingToken(33);

    private const string SecondPublicOrderId = "ORD_zyxwvutsrqponmlkjihgfe";

    /// <summary>X41: a well-formed synthetic token (the bytes 65 to 96) that no link has, so the API answers 404.</summary>
    private static readonly string UnknownTrackingToken = SyntheticTrackingToken(65);

    private const string LookupPath = "/api/v1/tracking/";
    private const string LoadingHeading = "Consultando tu envío…";
    private const string NotFoundHeading = "No pudimos encontrar este seguimiento.";

    [Fact]
    [Trait("Category", "PublicTrackingPwa")]
    public async Task Real_api_signalr_next_and_chromium_render_without_persisting_or_logging_token()
    {
        // The API allows the web origin before next starts; the lease keeps its port until the test ends.
        using var nextPort = LoopbackPortLease.Acquire();
        var nextOrigin = $"http://127.0.0.1:{nextPort.Port}";
        var recorder = new RealtimeAuthorizationRecorder();
        await using var api = new RealtimeKestrelWebApplicationFactory(
            database.ApplicationConnectionString,
            recorder,
            allowedOrigin: nextOrigin,
            configurationOverrides: new Dictionary<string, string?>
            {
                ["PublicTracking:AllowedOrigins:0"] = nextOrigin,
                ["PublicTracking:LookupPermitLimit"] = "1000",
            },
            useHttps: true);
        var apiAddress = api.Start();
        await using var web = await DriverStopsNextServer.StartProductionAsync(
            apiAddress.GetLeftPart(UriPartial.Authority),
            nextPort,
            runtimeEnvironment: new Dictionary<string, string>
            {
                ["PAQUETERIA_PRIVACY_NOTICE_URL"] = PrivacyNoticeUrl,
            });
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(
            new BrowserTypeLaunchOptions { Headless = true });

        foreach (var scenario in new (int Width, int Height, string? TimezoneId)[]
                 {
                     (320, 568, null),
                     (430, 932, null),
                     (390, 844, "America/New_York"),
                 })
        {
            await using var context = await browser.NewContextAsync(
                new BrowserNewContextOptions
                {
                    ViewportSize = new ViewportSize
                    {
                        Width = scenario.Width,
                        Height = scenario.Height,
                    },
                    TimezoneId = scenario.TimezoneId,
                    // Scoped to this context only: the API listens on loopback
                    // TLS with a certificate generated for this test process.
                    IgnoreHTTPSErrors = true,
                });
            var page = await context.NewPageAsync();
            if (scenario.TimezoneId is not null)
            {
                await RouteTimeZoneProjectionAsync(page);
            }

            var observedRequests = new ConcurrentQueue<IRequest>();
            var hubResponses = new ConcurrentQueue<string>();
            var browserDiagnostics = new ConcurrentQueue<string>();
            page.Request += (_, request) => observedRequests.Enqueue(request);
            page.Console += (_, message) =>
            {
                if (message.Type == "error")
                {
                    browserDiagnostics.Enqueue(Redact(message.Text));
                }
            };
            page.PageError += (_, error) =>
                browserDiagnostics.Enqueue(Redact(error));
            page.Response += (_, browserResponse) =>
            {
                var uri = new Uri(browserResponse.Url);
                if (uri.AbsolutePath.StartsWith(
                        "/hubs/tracking",
                        StringComparison.Ordinal))
                {
                    hubResponses.Enqueue(
                        $"{browserResponse.Status}:{uri.AbsolutePath}");
                }
            };

            var response = await page.GotoAsync(
                new Uri(
                    web.BaseAddress,
                    $"/track/{PostgreSqlSecurityWebApplicationFactory.ValidTrackingToken}")
                .AbsoluteUri);
            Assert.NotNull(response);
            await page.GetByText(
                    PostgreSqlSecurityWebApplicationFactory.ValidPublicOrderId,
                    new() { Exact = true })
                .WaitForAsync();
            await page.Locator(".trackingStatus").GetByText(
                    "En reparto",
                    new() { Exact = true })
                .WaitForAsync();
            if (!await recorder.WaitForNextTrackingAcceptedAsync(
                    TimeSpan.FromSeconds(10)))
            {
                throw new InvalidOperationException(
                    $"Tracking did not connect. authorizations={recorder.TrackingCount}; " +
                    $"exception={recorder.TrackingException?.GetType().Name ?? "none"}; " +
                    $"responses={string.Join(',', hubResponses)}; " +
                    $"browser={string.Join(" | ", browserDiagnostics)}; " +
                    $"csp={(await response.AllHeadersAsync())["content-security-policy"]}; " +
                    $"ui={await page.Locator(".trackingUpdate").InnerTextAsync()}");
            }

            Assert.Equal(
                "no-referrer",
                (await response.AllHeadersAsync())["referrer-policy"]);
            var cacheControl = (await response.AllHeadersAsync())["cache-control"]
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(directive => directive.ToLowerInvariant())
                .ToArray();
            Assert.Contains("no-store", cacheControl);
            Assert.Contains("private", cacheControl);
            Assert.DoesNotContain("public", cacheControl);
            Assert.Equal(
                "noindex, nofollow, noarchive",
                (await response.AllHeadersAsync())["x-robots-tag"]);
            Assert.False(await page.EvaluateAsync<bool>(
                "() => document.documentElement.scrollWidth > document.documentElement.clientWidth"));
            await AssertPrivacyNoticeLinkAsync(page);
            if (scenario.TimezoneId is not null)
            {
                await AssertMazatlanRenderingAsync(page);
            }

            var apiRequest = observedRequests.Single(request =>
                request.Url.Contains("/api/v1/tracking/", StringComparison.Ordinal));
            var apiHeaders = await apiRequest.AllHeadersAsync();
            Assert.False(apiHeaders.ContainsKey("authorization"));
            Assert.False(apiHeaders.ContainsKey("cookie"));
            Assert.False(apiHeaders.ContainsKey("x-organization-id"));
            Assert.Equal(
                string.Empty,
                await page.EvaluateAsync<string>("() => document.referrer"));

            var persistence = await page.EvaluateAsync<PersistenceEvidence>(
                """
                async () => {
                  const cached = [];
                  for (const key of await caches.keys()) {
                    const cache = await caches.open(key);
                    for (const request of await cache.keys()) cached.push(request.url);
                  }
                  return {
                    local: Object.keys(localStorage)
                      .filter(key => !key.startsWith("__next_")),
                    session: Object.keys(sessionStorage)
                      .filter(key => !key.startsWith("__next_")),
                    databases: indexedDB.databases
                      ? (await indexedDB.databases())
                          .map(value => value.name ?? "")
                          .filter(name => !name.startsWith("__next_"))
                      : [],
                    cached,
                  };
                }
                """);
            Assert.Empty(persistence.Local);
            Assert.Empty(persistence.Session);
            Assert.DoesNotContain(
                persistence.Cached,
                value =>
                    value.Contains("/track", StringComparison.Ordinal) ||
                    value.Contains("/api/v1/tracking", StringComparison.Ordinal) ||
                    value.Contains("/hubs/tracking", StringComparison.Ordinal));

            var apiCount = observedRequests.Count(request =>
                request.Url.Contains("/api/v1/tracking/", StringComparison.Ordinal));
            await page.GotoAsync(new Uri(web.BaseAddress, "/track/not-valid").AbsoluteUri);
            await page.GetByText(
                    "No pudimos encontrar este seguimiento.",
                    new() { Exact = true })
                .WaitForAsync();
            await AssertPrivacyNoticeLinkAsync(page);
            Assert.DoesNotContain(
                observedRequests,
                request => request.Url.StartsWith("https://avisos.synthetic.test", StringComparison.Ordinal));
            Assert.Equal(
                apiCount,
                observedRequests.Count(request =>
                    request.Url.Contains("/api/v1/tracking/", StringComparison.Ordinal)));
        }

        Assert.False(web.OutputContains(
            PostgreSqlSecurityWebApplicationFactory.ValidTrackingToken));
    }

    /// <summary>
    /// X41 ("Corregirlo"): an App Router soft navigation between two synthetic tracking links, made with the router that
    /// next/link and useRouter drive (<c>window.next.router.push</c>), follows the address. The second link shows with
    /// nothing of the first from the first render after the address changes, it is requested and gets its own
    /// TrackingHub connection while the first one closes. Back and Forward, with a router that has to fetch the restored
    /// page and is held, never paint the previous link at the new address; the same link (a query change) never
    /// resets. A malformed link and an unknown one show the uniform not-found view, the malformed one without a
    /// request. The document loads once.
    /// </summary>
    [Fact]
    [Trait("Category", "PublicTrackingPwa")]
    public async Task Soft_navigation_between_tracking_links_follows_the_address_without_leftovers()
    {
        await SeedSecondTrackingLinkAsync();
        using var nextPort = LoopbackPortLease.Acquire();
        var nextOrigin = $"http://127.0.0.1:{nextPort.Port}";
        var recorder = new RealtimeAuthorizationRecorder();
        await using var api = new RealtimeKestrelWebApplicationFactory(
            database.ApplicationConnectionString,
            recorder,
            allowedOrigin: nextOrigin,
            configurationOverrides: new Dictionary<string, string?>
            {
                ["PublicTracking:AllowedOrigins:0"] = nextOrigin,
                ["PublicTracking:LookupPermitLimit"] = "1000",
            },
            useHttps: true);
        var apiAddress = api.Start();
        await using var web = await DriverStopsNextServer.StartProductionAsync(
            apiAddress.GetLeftPart(UriPartial.Authority),
            nextPort,
            runtimeEnvironment: new Dictionary<string, string>
            {
                ["PAQUETERIA_PRIVACY_NOTICE_URL"] = PrivacyNoticeUrl,
            });
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(
            new BrowserTypeLaunchOptions { Headless = true });
        await using var context = await browser.NewContextAsync(
            new BrowserNewContextOptions
            {
                ViewportSize = new ViewportSize { Width = 390, Height = 844 },
                // Scoped to this context only: the API listens on loopback TLS with a certificate generated for this
                // test process.
                IgnoreHTTPSErrors = true,
            });

        // The server renders the generic shell for /track/<token>: its markup never holds the token. Next's inline
        // router payload (<script> elements) repeats the request address, as it does for every App Router page.
        var serverRender = await context.APIRequest.GetAsync(
            new Uri(web.BaseAddress, $"/track/{PostgreSqlSecurityWebApplicationFactory.ValidTrackingToken}").AbsoluteUri);
        Assert.Equal(200, serverRender.Status);
        var serverMarkup = Regex.Replace(
            await serverRender.TextAsync(),
            "<script\\b[^>]*>.*?</script>",
            string.Empty,
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        Assert.Contains($"<h1>{LoadingHeading}</h1>", serverMarkup, StringComparison.Ordinal);
        Assert.DoesNotContain(
            PostgreSqlSecurityWebApplicationFactory.ValidTrackingToken,
            serverMarkup,
            StringComparison.Ordinal);

        var page = await context.NewPageAsync();
        await page.AddInitScriptAsync(BeforeRouterSamplerScript);
        var rscDelay = new RscDelay();
        await page.RouteAsync(
            $"{web.BaseAddress.GetLeftPart(UriPartial.Authority)}/track/**",
            async route =>
            {
                var headers = await route.Request.AllHeadersAsync();
                if (rscDelay.Enabled && headers.TryGetValue("rsc", out var rsc) && rsc == "1")
                {
                    rscDelay.Delayed.Enqueue(new Uri(route.Request.Url).AbsolutePath);
                    await Task.Delay(RscDelayMilliseconds);
                }

                await route.ContinueAsync();
            });
        var lookups = new ConcurrentQueue<string>();
        var documentLoads = 0;
        page.Request += (_, request) =>
        {
            if (request.IsNavigationRequest && request.Frame == page.MainFrame)
            {
                Interlocked.Increment(ref documentLoads);
            }

            var path = new Uri(request.Url).AbsolutePath;
            if (path.StartsWith(LookupPath, StringComparison.Ordinal))
            {
                lookups.Enqueue(path[LookupPath.Length..]);
            }
        };

        await page.GotoAsync(
            new Uri(web.BaseAddress, $"/track/{PostgreSqlSecurityWebApplicationFactory.ValidTrackingToken}")
                .AbsoluteUri);
        await ExpectTrackingAsync(page, PostgreSqlSecurityWebApplicationFactory.ValidPublicOrderId, "En reparto");
        Assert.True(await recorder.WaitForNextTrackingAcceptedAsync(TimeSpan.FromSeconds(10)));
        AssertOnlyRequested(lookups, 0, PostgreSqlSecurityWebApplicationFactory.ValidTrackingToken);
        await page.EvaluateAsync(RecordRendersScript);

        // A → B, in the same document.
        var sent = lookups.Count;
        await SoftNavigateAsync(page, $"/track/{SecondTrackingToken}");
        await ExpectTrackingAsync(page, SecondPublicOrderId, "En tránsito");
        await AssertShowsNothingOfAsync(page, PostgreSqlSecurityWebApplicationFactory.ValidPublicOrderId, "En reparto");
        AssertOnlyRequested(lookups, sent, SecondTrackingToken);
        await AssertEveryRenderAtAddressAsync(
            page,
            $"/track/{SecondTrackingToken}",
            PostgreSqlSecurityWebApplicationFactory.ValidPublicOrderId);
        Assert.True(await recorder.WaitForNextTrackingAcceptedAsync(TimeSpan.FromSeconds(10)));
        Assert.True(await recorder.WaitForNextTrackingClosedAsync(TimeSpan.FromSeconds(10)));

        // Back to A, then Forward to B, each with a slow router: Back/Forward (popstate) changes the address before the
        // router handles it, and router.refresh() has dropped Next's back/forward cache, so the router must fetch the
        // restored page, and that fetch is held for 1.5 s. Every painted frame at the new
        // address, and the view right after the router's own popstate listener, show nothing of the previous link.
        sent = lookups.Count;
        var firstAddress = $"/track/{PostgreSqlSecurityWebApplicationFactory.ValidTrackingToken}";
        var secondAddress = $"/track/{SecondTrackingToken}";
        await TraverseWithSlowRouterAsync(page, rscDelay, back: true, firstAddress);
        await ExpectTrackingAsync(page, PostgreSqlSecurityWebApplicationFactory.ValidPublicOrderId, "En reparto");
        await AssertShowsNothingOfAsync(page, SecondPublicOrderId, "En tránsito");
        await AssertNoPaintedFrameShowsAsync(page, firstAddress, SecondPublicOrderId);
        AssertOnlyRequested(lookups, sent, PostgreSqlSecurityWebApplicationFactory.ValidTrackingToken);
        Assert.True(await recorder.WaitForNextTrackingAcceptedAsync(TimeSpan.FromSeconds(10)));
        Assert.True(await recorder.WaitForNextTrackingClosedAsync(TimeSpan.FromSeconds(10)));

        sent = lookups.Count;
        await TraverseWithSlowRouterAsync(page, rscDelay, back: false, secondAddress);
        await ExpectTrackingAsync(page, SecondPublicOrderId, "En tránsito");
        await AssertShowsNothingOfAsync(page, PostgreSqlSecurityWebApplicationFactory.ValidPublicOrderId, "En reparto");
        await AssertNoPaintedFrameShowsAsync(page, secondAddress, PostgreSqlSecurityWebApplicationFactory.ValidPublicOrderId);
        AssertOnlyRequested(lookups, sent, SecondTrackingToken);
        Assert.True(await recorder.WaitForNextTrackingAcceptedAsync(TimeSpan.FromSeconds(10)));
        Assert.True(await recorder.WaitForNextTrackingClosedAsync(TimeSpan.FromSeconds(10)));

        // Control, the same link: a push that only adds a query, then Back and Forward with the same slow router. B
        // stays on screen in every painted frame, with no loading view, and nothing is requested again.
        sent = lookups.Count;
        await StartFrameSamplingAsync(page);
        await SoftNavigateAsync(page, $"{secondAddress}?vista=1");
        await TraverseWithSlowRouterAsync(page, rscDelay, back: true, secondAddress, sample: false);
        await TraverseWithSlowRouterAsync(page, rscDelay, back: false, $"{secondAddress}?vista=1", sample: false);
        var unchanged = await ReadFramesAsync(page);
        Assert.Contains(unchanged, frame => frame.Phase == "frame");
        Assert.All(
            unchanged.Where(frame => frame.Phase != "before-router"),
            frame =>
            {
                Assert.Contains(SecondPublicOrderId, frame.Text, StringComparison.Ordinal);
                Assert.DoesNotContain(LoadingHeading, frame.Text, StringComparison.Ordinal);
            });
        Assert.Equal(sent, lookups.Count);

        // A malformed link: the uniform not-found view, without a request, and B's connection closes.
        sent = lookups.Count;
        await page.EvaluateAsync(RecordRendersScript);
        await SoftNavigateAsync(page, "/track/not-valid");
        await page.Locator("main h1").GetByText(NotFoundHeading, new() { Exact = true }).WaitForAsync();
        await AssertShowsNothingOfAsync(page, SecondPublicOrderId, "En tránsito");
        await AssertEveryRenderAtAddressAsync(
            page,
            "/track/not-valid",
            SecondPublicOrderId);
        Assert.True(await recorder.WaitForNextTrackingClosedAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(sent, lookups.Count);

        // An unknown link: requested, answered 404 by the API, and the same not-found view.
        var unknownLookup = page.WaitForResponseAsync(response =>
            response.Url.EndsWith($"{LookupPath}{UnknownTrackingToken}", StringComparison.Ordinal));
        await SoftNavigateAsync(page, $"/track/{UnknownTrackingToken}");
        Assert.Equal(404, (await unknownLookup).Status);
        await page.Locator("main h1").GetByText(NotFoundHeading, new() { Exact = true }).WaitForAsync();
        await AssertPrivacyNoticeLinkAsync(page);
        AssertOnlyRequested(lookups, sent, UnknownTrackingToken);

        Assert.Equal(1, Volatile.Read(ref documentLoads));
        Assert.Equal("kept", await page.EvaluateAsync<string>("() => window.__x41Document"));
        foreach (var token in new[]
                 {
                     PostgreSqlSecurityWebApplicationFactory.ValidTrackingToken,
                     SecondTrackingToken,
                     UnknownTrackingToken,
                 })
        {
            Assert.False(web.OutputContains(token));
        }
    }

    /// <summary>
    /// Records, for every change of the page, the address and the text it shows, from now on. The document marker
    /// proves later that every navigation stayed in this document.
    /// </summary>
    private const string RecordRendersScript =
        """
        () => {
          window.__x41Document = "kept";
          window.__x41Observer?.disconnect();
          window.__x41Renders = [];
          window.__x41Observer = new MutationObserver(() => window.__x41Renders.push({
            path: location.pathname,
            text: document.querySelector("main")?.innerText ?? "",
          }));
          window.__x41Observer.observe(document.body, { subtree: true, childList: true, characterData: true });
        }
        """;

    private const int RscDelayMilliseconds = 1500;

    /// <summary>
    /// Registered before any page script, so it runs before the router's own popstate listener: what the document
    /// holds when the address has already changed and the router has not handled the traversal yet.
    /// </summary>
    private const string BeforeRouterSamplerScript =
        """
        addEventListener("popstate", () => window.__x41Frames?.push({
          path: location.pathname,
          text: document.querySelector("main")?.innerText ?? "",
          phase: "before-router",
        }));
        """;

    /// <summary>
    /// Samples, from now on, the address and the view at every animation frame (what is painted) and right after the
    /// router's own popstate listener.
    /// </summary>
    private const string StartFrameSamplingScript =
        """
        () => {
          const sample = phase => window.__x41Frames.push({
            path: location.pathname,
            text: document.querySelector("main")?.innerText ?? "",
            phase,
          });
          window.__x41Frames = [];
          if (!window.__x41AfterRouter) {
            window.__x41AfterRouter = true;
            addEventListener("popstate", () => sample("after-router"));
          }
          cancelAnimationFrame(window.__x41Raf);
          const tick = () => {
            sample("frame");
            window.__x41Raf = requestAnimationFrame(tick);
          };
          tick();
        }
        """;

    private static Task StartFrameSamplingAsync(IPage page) => page.EvaluateAsync(StartFrameSamplingScript);

    private static Task<SampledFrame[]> ReadFramesAsync(IPage page) =>
        page.EvaluateAsync<SampledFrame[]>("() => { cancelAnimationFrame(window.__x41Raf); return window.__x41Frames; }");

    /// <summary>
    /// Drops Next's back/forward cache (router.refresh()), holds the router's fetches of the restored page, and goes
    /// Back or Forward to <paramref name="pathAndQuery"/>, checking that the router fetched that page while held. With
    /// <paramref name="sample"/>, frames are sampled from just before the traversal.
    /// </summary>
    private static async Task TraverseWithSlowRouterAsync(
        IPage page,
        RscDelay rscDelay,
        bool back,
        string pathAndQuery,
        bool sample = true)
    {
        var refreshed = page.WaitForResponseAsync(response =>
            response.Request.Headers.TryGetValue("rsc", out var rsc) && rsc == "1");
        await page.EvaluateAsync("() => window.next.router.refresh()");
        await refreshed;
        if (sample)
        {
            await StartFrameSamplingAsync(page);
        }

        rscDelay.Enabled = true;
        var delayedBefore = rscDelay.Delayed.Count;
        if (back)
        {
            await page.GoBackAsync();
        }
        else
        {
            await page.GoForwardAsync();
        }

        await page.WaitForURLAsync(url => new Uri(url).PathAndQuery == pathAndQuery);
        await WaitForDelayedFetchAsync(rscDelay, delayedBefore, pathAndQuery.Split('?')[0]);
        rscDelay.Enabled = false;
    }

    /// <summary>The router fetched the restored page while the delay was on: the traversal had a slow router.</summary>
    private static async Task WaitForDelayedFetchAsync(RscDelay rscDelay, int delayedBefore, string path)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!rscDelay.Delayed.Skip(delayedBefore).Contains(path) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        Assert.Contains(path, rscDelay.Delayed.Skip(delayedBefore));
    }

    /// <summary>
    /// No frame painted at <paramref name="path"/>, and no view right after the router's popstate listener, held the
    /// previous link; the first such view was the loading view or the new link.
    /// </summary>
    private static async Task AssertNoPaintedFrameShowsAsync(IPage page, string path, string previousPublicOrderId)
    {
        var frames = (await ReadFramesAsync(page)).Where(frame => frame.Path == path).ToArray();
        var seen = frames.Where(frame => frame.Phase != "before-router").ToArray();
        Assert.Contains(seen, frame => frame.Phase == "after-router");
        Assert.Contains(seen, frame => frame.Phase == "frame");
        Assert.All(seen, frame => Assert.DoesNotContain(previousPublicOrderId, frame.Text, StringComparison.Ordinal));
        Assert.Contains(frames, frame => frame.Phase == "before-router");
    }

    /// <summary>The App Router soft navigation that next/link and useRouter().push make.</summary>
    private static async Task SoftNavigateAsync(IPage page, string path)
    {
        await page.EvaluateAsync("path => window.next.router.push(path)", path);
        await page.WaitForURLAsync($"**{path}");
    }

    private static async Task ExpectTrackingAsync(IPage page, string publicOrderId, string status)
    {
        await page.Locator(".trackingPublicId").GetByText(publicOrderId, new() { Exact = true }).WaitForAsync();
        await page.Locator(".trackingStatus").GetByText(status, new() { Exact = true }).WaitForAsync();
    }

    private static async Task AssertShowsNothingOfAsync(IPage page, params string[] previous)
    {
        var shown = await page.Locator("main").InnerTextAsync();
        foreach (var text in previous)
        {
            Assert.DoesNotContain(text, shown, StringComparison.Ordinal);
        }
    }

    /// <summary>
    /// Every change of the page once a push made the address <paramref name="path"/> (the router writes the history in
    /// the same commit as the new view) showed nothing of the previous link, and the first one showed the loading or
    /// not-found view, never the previous projection.
    /// </summary>
    private static async Task AssertEveryRenderAtAddressAsync(IPage page, string path, string previousPublicOrderId)
    {
        var renders = await page.EvaluateAsync<RecordedRender[]>("() => window.__x41Renders");
        var atAddress = renders.Where(render => render.Path == path).ToArray();
        Assert.NotEmpty(atAddress);
        Assert.All(atAddress, render => Assert.DoesNotContain(previousPublicOrderId, render.Text, StringComparison.Ordinal));
        Assert.True(
            atAddress[0].Text.Contains(LoadingHeading, StringComparison.Ordinal) ||
            atAddress[0].Text.Contains(NotFoundHeading, StringComparison.Ordinal),
            atAddress[0].Text);
    }

    /// <summary>Every lookup sent since <paramref name="since"/> was for <paramref name="token"/>, and there was one.</summary>
    private static void AssertOnlyRequested(ConcurrentQueue<string> lookups, int since, string token)
    {
        var sent = lookups.Skip(since).ToArray();
        Assert.NotEmpty(sent);
        Assert.All(sent, link => Assert.Equal(token, link));
    }

    /// <summary>
    /// X41: a second link on its own synthetic order (a copy of the seeded one, in transit, with one public event),
    /// added once to this class's database. The seeded link and every other test of the class stay as they were.
    /// </summary>
    private async Task SeedSecondTrackingLinkAsync()
    {
        await using var connection = new NpgsqlConnection(database.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO pricing.quotes
            SELECT (pg_catalog.jsonb_populate_record(
                NULL::pricing.quotes,
                pg_catalog.to_jsonb(source) ||
                pg_catalog.jsonb_build_object('id','55555555-5555-5555-5555-5555555555b2'))).*
            FROM pricing.quotes source
            WHERE id='55555555-5555-5555-5555-555555555555'
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO orders.orders
            SELECT (pg_catalog.jsonb_populate_record(
                NULL::orders.orders,
                pg_catalog.to_jsonb(source) ||
                pg_catalog.jsonb_build_object(
                    'id','66666666-6666-6666-6666-6666666666b2',
                    'quote_id','55555555-5555-5555-5555-5555555555b2',
                    'public_id',@public_id,
                    'status','IN_TRANSIT',
                    'version',2))).*
            FROM orders.orders source
            WHERE id='66666666-6666-6666-6666-666666666666'
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO orders.public_tracking_tokens(id,order_id,owner_org_id,token_hash,expires_at,revoked_at)
            VALUES (
              '77777777-7777-7777-7777-7777777777b2',
              '66666666-6666-6666-6666-6666666666b2',
              '11111111-1111-1111-1111-111111111111',
              extensions.digest(pg_catalog.convert_to(@token,'UTF8'),'sha256'),
              clock_timestamp()+interval '1 day',
              NULL)
            ON CONFLICT (id) DO NOTHING;

            INSERT INTO orders.order_events(id,order_id,owner_org_id,aggregate_version,event_type,public_event_code,payload,occurred_at)
            VALUES (
              '88888888-8888-8888-8888-8888888888b2',
              '66666666-6666-6666-6666-6666666666b2',
              '11111111-1111-1111-1111-111111111111',
              1,'PICKED_UP','PICKED_UP','{}',clock_timestamp()-interval '2 minutes')
            ON CONFLICT (id) DO NOTHING;
            """,
            connection);
        command.Parameters.AddWithValue("public_id", SecondPublicOrderId);
        command.Parameters.AddWithValue("token", SecondTrackingToken);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// A synthetic tracking token derived when the suite runs: the canonical Base64URL (no padding) of the 32 bytes
    /// <paramref name="first"/>, <paramref name="first"/> + 1, and so on.
    /// </summary>
    private static string SyntheticTrackingToken(int first) =>
        System.Buffers.Text.Base64Url.EncodeToString(
            Enumerable.Range(first, 32).Select(value => (byte)value).ToArray());

    private sealed class SampledFrame
    {
        public string Path { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
        public string Phase { get; set; } = string.Empty;
    }

    /// <summary>The switch and the record of the delay that the test puts on the router's fetches (RSC requests).</summary>
    private sealed class RscDelay
    {
        private volatile bool _enabled;

        public bool Enabled
        {
            get => _enabled;
            set => _enabled = value;
        }

        public ConcurrentQueue<string> Delayed { get; } = new();
    }

    private sealed class RecordedRender
    {
        public string Path { get; set; } = string.Empty;
        public string Text { get; set; } = string.Empty;
    }

    /// <summary>
    /// TRK-PRIVACY-NOTICE-LINK-2026-12-24 (owner answers V2, W1, W2 and W3): the view ends with exactly one
    /// «Aviso de privacidad» link to the configured notice, opened in a new tab without opener or referrer.
    /// </summary>
    private static async Task AssertPrivacyNoticeLinkAsync(IPage page)
    {
        var link = page.Locator("footer.trackingFooter a");
        await link.WaitForAsync();
        Assert.Equal(1, await link.CountAsync());
        Assert.Equal("Aviso de privacidad", (await link.InnerTextAsync()).Trim());
        Assert.Equal(PrivacyNoticeUrl, await link.GetAttributeAsync("href"));
        Assert.Equal("_blank", await link.GetAttributeAsync("target"));
        Assert.Equal("noopener noreferrer", await link.GetAttributeAsync("rel"));
        Assert.Equal(1, await page.GetByRole(AriaRole.Link, new() { Name = "Aviso de privacidad", Exact = true }).CountAsync());
        Assert.True(await link.EvaluateAsync<bool>(
            "element => element.getBoundingClientRect().height >= 44 && element.closest('.trackingCard') !== null"));
    }

    private static Task RouteTimeZoneProjectionAsync(IPage page) =>
        page.RouteAsync(
            "**/api/v1/tracking/**",
            route => route.FulfillAsync(new RouteFulfillOptions
            {
                Status = 200,
                ContentType = "application/json; charset=utf-8",
                Body = JsonSerializer.Serialize(new
                {
                    public_id = PostgreSqlSecurityWebApplicationFactory.ValidPublicOrderId,
                    public_status = "OUT_FOR_DELIVERY",
                    aggregate_version = 3,
                    estimated_window = new
                    {
                        from = PreviousDayTimestamp,
                        to = WindowEndTimestamp,
                    },
                    timeline = new[]
                    {
                        new
                        {
                            code = "OUT_FOR_DELIVERY",
                            occurred_at = PreviousDayTimestamp,
                        },
                    },
                }),
            }));

    private static async Task AssertMazatlanRenderingAsync(IPage page)
    {
        Assert.Equal(
            "America/New_York",
            await page.EvaluateAsync<string>(
                "() => Intl.DateTimeFormat().resolvedOptions().timeZone"));
        await page.GetByText(
                "Horarios mostrados en hora de Mazatlán.",
                new() { Exact = true })
            .WaitForAsync();

        var expectedTimeline = await FormatInMazatlanAsync(
            page,
            PreviousDayTimestamp);
        var newYorkTimeline = await FormatInRecipientTimeZoneAsync(
            page,
            PreviousDayTimestamp);
        Assert.NotEqual(expectedTimeline, newYorkTimeline);
        Assert.Equal(
            expectedTimeline,
            (await page.Locator(".trackingTimeline time").First.TextContentAsync())?.Trim());

        var expectedWindow =
            $"{expectedTimeline} – {await FormatInMazatlanAsync(page, WindowEndTimestamp)}";
        Assert.Equal(
            expectedWindow,
            (await page
                .Locator("section[aria-labelledby='tracking-window-title'] p")
                .TextContentAsync())?.Trim());

        var lastUpdated = page.Locator(".trackingUpdate time");
        await lastUpdated.WaitForAsync();
        var lastUpdatedIso = await lastUpdated.GetAttributeAsync("datetime");
        Assert.NotNull(lastUpdatedIso);
        var expectedLastUpdated = await FormatInMazatlanAsync(page, lastUpdatedIso);
        var newYorkLastUpdated = await FormatInRecipientTimeZoneAsync(
            page,
            lastUpdatedIso);
        Assert.NotEqual(expectedLastUpdated, newYorkLastUpdated);
        Assert.Equal(
            expectedLastUpdated,
            (await lastUpdated.TextContentAsync())?.Trim());
    }

    private static Task<string> FormatInMazatlanAsync(
        IPage page,
        string value) =>
        page.EvaluateAsync<string>(
            """
            value => new Intl.DateTimeFormat("es-MX", {
              dateStyle: "medium",
              timeStyle: "short",
              timeZone: "America/Mazatlan",
              hourCycle: "h23",
            }).format(new Date(value))
            """,
            value);

    private static Task<string> FormatInRecipientTimeZoneAsync(
        IPage page,
        string value) =>
        page.EvaluateAsync<string>(
            """
            value => new Intl.DateTimeFormat("es-MX", {
              dateStyle: "medium",
              timeStyle: "short",
              hourCycle: "h23",
            }).format(new Date(value))
            """,
            value);

    private sealed class PersistenceEvidence
    {
        public string[] Local { get; set; } = [];
        public string[] Session { get; set; } = [];
        public string[] Databases { get; set; } = [];
        public string[] Cached { get; set; } = [];
    }

    private static string Redact(string value) =>
        value.Replace(
            PostgreSqlSecurityWebApplicationFactory.ValidTrackingToken,
            "[redacted]",
            StringComparison.Ordinal);
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class PublicTrackingPwaCollection
    : ICollectionFixture<PostgreSqlSecurityWebApplicationFactory>
{
    public const string Name = "PublicTrackingPwa";
}
