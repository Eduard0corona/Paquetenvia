using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Playwright;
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
