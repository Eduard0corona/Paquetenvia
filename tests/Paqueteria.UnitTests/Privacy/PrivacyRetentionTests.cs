using System.Diagnostics.Metrics;
using System.Text.Json;
using Incidents.Infrastructure;
using Incidents.Infrastructure.Retention;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Application.Scheduling;
using Paqueteria.Infrastructure.Privacy.Retention;

namespace Paqueteria.UnitTests.Privacy;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006): the terms, the cycle (discovery paging, step order, failures and
/// validation), the job outcomes (DRY_RUN_RECORDS_DUE), the settings, the audit payload, the Worker composition and the
/// SQL of the incidents_descriptions step. Whether a record is due is decided in SQL and tested against PostgreSQL.
/// </summary>
public sealed class PrivacyRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 9, 30, 0, TimeSpan.Zero);

    [Fact]
    public void The_terms_are_the_notice_terms_and_the_photo_term_leaves_room_for_the_recoverable_copy()
    {
        Assert.Equal("RETENTION-DELETIONS-2026-12-26", PrivacyRetentionTerms.DecisionId);
        Assert.Equal(90, PrivacyRetentionTerms.ContactDays);
        Assert.Equal(90, PrivacyRetentionTerms.IncidentDescriptionDays);
        Assert.Equal(330, PrivacyRetentionTerms.PhotoDays);
        Assert.Equal(7, PrivacyRetentionTerms.QuarantineDays);
        Assert.Equal(14, PrivacyRetentionTerms.UpcomingDays);
        // AI-24 photo_term_guard.
        Assert.True(PrivacyRetentionTerms.PhotoDays + PrivacyRetentionTerms.PhotoSoftDeleteDays +
            PrivacyRetentionTerms.PhotoTermMarginDays <= 365);
        Assert.Equal(
            ["SHIPMENT_ENDED", "NO_ACTIVITY", "UNUSED_QUOTE", "UNREFERENCED_LOCATION", "INCIDENT_CLOSED"],
            PrivacyRetentionRules.All);
    }

    [Fact]
    public async Task The_cycle_pages_every_organization_and_runs_each_step_in_order_with_one_clock()
    {
        var organizations = Organizations(5);
        var discovery = new FakeDiscovery(organizations);
        var log = new List<string>();
        var late = new FakeStep("b_step", 20, PrivacyRetentionRules.ShipmentEnded, new PrivacyRetentionCounts(1, 2, 1, 0)) { Log = log };
        var early = new FakeStep("a_step", 10, PrivacyRetentionRules.IncidentClosed, new PrivacyRetentionCounts(3, 0, 3, 0)) { Log = log };
        var cycle = new PrivacyRetentionCycle(discovery, [late, early], new FixedTime(Now));

        var result = await cycle.RunAsync(new PrivacyRetentionPolicy(2, 7, 3, 4, dryRun: false), CancellationToken.None);

        Assert.Equal(["a_step", "b_step"], cycle.Steps.Select(step => step.Name));
        Assert.Equal(new (Guid?, int)[] { (null, 2), (organizations[1], 2), (organizations[3], 2) }, discovery.Calls);
        Assert.Equal(5, result.Organizations);
        Assert.Equal(organizations, early.Requests.Select(request => request.OrganizationId));
        Assert.Equal(organizations, late.Requests.Select(request => request.OrganizationId));
        Assert.All(early.Requests.Concat(late.Requests), request =>
        {
            Assert.Equal(Now, request.AsOf);
            Assert.False(request.DryRun);
            Assert.Equal(7, request.BatchSize);
            Assert.Equal(3, request.PhotoBatchSize);
            Assert.Equal(4, request.MaxBatches);
        });
        Assert.Equal(new PrivacyRetentionCounts(15, 0, 15, 0), result.Records[("a_step", PrivacyRetentionRules.IncidentClosed)]);
        Assert.Equal(new PrivacyRetentionCounts(5, 10, 5, 0), result.Records[("b_step", PrivacyRetentionRules.ShipmentEnded)]);
        Assert.Equal((20, 10, 20, 0, 0), (result.Due, result.Upcoming, result.Erased, result.Skipped, result.Failed));
        Assert.False(result.Capped);

        // Within an organization the steps run in order.
        Assert.Equal(
            organizations.SelectMany(organization => new[] { $"a_step:{organization}", $"b_step:{organization}" }),
            log);
    }

    [Fact]
    public async Task A_full_last_page_asks_once_more_and_an_empty_one_ends_the_cycle()
    {
        var organizations = Organizations(4);
        var discovery = new FakeDiscovery(organizations);
        var step = new FakeStep("a_step", 10, PrivacyRetentionRules.IncidentClosed, PrivacyRetentionCounts.None);

        var result = await new PrivacyRetentionCycle(discovery, [step], new FixedTime(Now))
            .RunAsync(new PrivacyRetentionPolicy(2, 1, 1, 1, dryRun: true), CancellationToken.None);

        Assert.Equal(new (Guid?, int)[] { (null, 2), (organizations[1], 2), (organizations[3], 2) }, discovery.Calls);
        Assert.Equal(4, result.Organizations);
        Assert.All(step.Requests, request => Assert.True(request.DryRun));
    }

    [Fact]
    public async Task A_failing_step_is_counted_and_every_other_organization_and_step_still_runs()
    {
        var organizations = Organizations(3);
        var failing = new FakeStep("a_step", 10, PrivacyRetentionRules.IncidentClosed, new PrivacyRetentionCounts(1, 0, 1, 0))
        {
            FailFor = organizations[1],
        };
        var other = new FakeStep("b_step", 20, PrivacyRetentionRules.ShipmentEnded, new PrivacyRetentionCounts(0, 1, 0, 0));

        var result = await new PrivacyRetentionCycle(new FakeDiscovery(organizations), [failing, other], new FixedTime(Now))
            .RunAsync(new PrivacyRetentionPolicy(10, 1, 1, 1, dryRun: false), CancellationToken.None);

        Assert.Equal(1, result.Failed);
        Assert.Equal(1, result.FailedByStep["a_step"]);
        Assert.Equal(["TimeoutException"], result.FailureTypes);
        Assert.Equal(new PrivacyRetentionCounts(2, 0, 2, 0), result.Records[("a_step", PrivacyRetentionRules.IncidentClosed)]);
        Assert.Equal(3, other.Requests.Count);
    }

    [Fact]
    public async Task Cancellation_stops_the_cycle_instead_of_being_counted_as_a_failure()
    {
        using var cancellation = new CancellationTokenSource();
        var step = new FakeStep("a_step", 10, PrivacyRetentionRules.IncidentClosed, PrivacyRetentionCounts.None)
        {
            OnRun = cancellation.Cancel,
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new PrivacyRetentionCycle(new FakeDiscovery(Organizations(2)), [step], new FixedTime(Now))
                .RunAsync(new PrivacyRetentionPolicy(10, 1, 1, 1, dryRun: false), cancellation.Token));
    }

    [Theory]
    [InlineData("too_many")]
    [InlineData("empty")]
    [InlineData("descending")]
    [InlineData("repeated")]
    [InlineData("cursor")]
    public async Task A_discovery_page_that_breaks_the_contract_fails_the_cycle(string defect)
    {
        var ordered = Organizations(3);
        var page = defect switch
        {
            "too_many" => ordered,
            "empty" => [ordered[0], Guid.Empty],
            "descending" => [ordered[1], ordered[0]],
            "repeated" => [ordered[0], ordered[0]],
            _ => [ordered[0], ordered[1]],
        };
        var discovery = new FakeDiscovery([]) { Override = defect == "cursor" ? null : page };
        if (defect == "cursor")
        {
            discovery.Pages.Enqueue([ordered[0], ordered[1]]);
            discovery.Pages.Enqueue([ordered[1], ordered[2]]);
        }

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new PrivacyRetentionCycle(discovery, [], new FixedTime(Now))
                .RunAsync(new PrivacyRetentionPolicy(2, 1, 1, 1, dryRun: true), CancellationToken.None));
        Assert.Equal("PRIVACY_RETENTION_DISCOVERY_OUT_OF_RANGE", exception.Message);
    }

    [Fact]
    public void Organization_order_is_the_PostgreSQL_uuid_order()
    {
        var low = Guid.Parse("00000000-0000-0000-0000-0000000000ff");
        var high = Guid.Parse("01000000-0000-0000-0000-000000000000");
        // Guid.CompareTo orders by the little-endian first field; PostgreSQL compares the 16 bytes as written.
        Assert.True(PrivacyRetentionCycle.IsAscendingInPostgreSqlOrder(low, high));
        Assert.False(PrivacyRetentionCycle.IsAscendingInPostgreSqlOrder(high, low));
        Assert.False(PrivacyRetentionCycle.IsAscendingInPostgreSqlOrder(low, low));
    }

    [Fact]
    public async Task A_step_result_outside_its_rules_or_an_erasure_during_a_dry_run_is_a_failure()
    {
        var organizations = Organizations(1);
        foreach (var (dryRun, step) in new (bool, FakeStep)[]
                 {
                     (false, new FakeStep("a_step", 10, PrivacyRetentionRules.IncidentClosed, PrivacyRetentionCounts.None)
                     {
                         ResultRule = PrivacyRetentionRules.ShipmentEnded,
                     }),
                     (false, new FakeStep("a_step", 10, PrivacyRetentionRules.IncidentClosed, new PrivacyRetentionCounts(-1, 0, 0, 0))),
                     (true, new FakeStep("a_step", 10, PrivacyRetentionRules.IncidentClosed, new PrivacyRetentionCounts(1, 0, 1, 0))),
                 })
        {
            var result = await new PrivacyRetentionCycle(new FakeDiscovery(organizations), [step], new FixedTime(Now))
                .RunAsync(new PrivacyRetentionPolicy(10, 1, 1, 1, dryRun), CancellationToken.None);
            Assert.Equal(1, result.Failed);
            Assert.Empty(result.Records);
        }
    }

    [Fact]
    public void Steps_need_a_fixed_lower_case_name_known_rules_and_a_unique_name()
    {
        var discovery = new FakeDiscovery([]);
        foreach (var invalid in new[]
                 {
                     new FakeStep("Incidents", 1, PrivacyRetentionRules.IncidentClosed, PrivacyRetentionCounts.None),
                     new FakeStep("", 1, PrivacyRetentionRules.IncidentClosed, PrivacyRetentionCounts.None),
                     new FakeStep("a_step", 1, "UNKNOWN", PrivacyRetentionCounts.None),
                 })
        {
            Assert.Throws<ArgumentException>(() => new PrivacyRetentionCycle(discovery, [invalid], new FixedTime(Now)));
        }

        Assert.Throws<ArgumentException>(() => new PrivacyRetentionCycle(
            discovery,
            [
                new FakeStep("a_step", 1, PrivacyRetentionRules.IncidentClosed, PrivacyRetentionCounts.None),
                new FakeStep("a_step", 2, PrivacyRetentionRules.ShipmentEnded, PrivacyRetentionCounts.None),
            ],
            new FixedTime(Now)));
    }

    [Fact]
    public void Policies_and_requests_stay_inside_the_AI24_bounds()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PrivacyRetentionPolicy(0, 1, 1, 1, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PrivacyRetentionPolicy(1_001, 1, 1, 1, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PrivacyRetentionPolicy(1, 1_001, 1, 1, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PrivacyRetentionPolicy(1, 1, 101, 1, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PrivacyRetentionPolicy(1, 1, 1, 101, true));
        Assert.Throws<ArgumentException>(() => new PrivacyRetentionStepRequest(Guid.Empty, Now, true, 1, 1, 1));
        Assert.Throws<ArgumentException>(() => new PrivacyRetentionStepRequest(
            Guid.NewGuid(), new DateTimeOffset(2026, 12, 26, 9, 30, 0, TimeSpan.FromHours(-7)), true, 1, 1, 1));
    }

    [Fact]
    public void The_settings_default_to_off_and_dry_run_and_are_bounded()
    {
        var defaults = new PrivacyRetentionOptions();
        Assert.False(defaults.Enabled);
        Assert.True(defaults.DryRun);
        Assert.Equal(
            (3_600, 100, 200, 20, 10),
            (defaults.PollIntervalSeconds, defaults.OrganizationPageSize, defaults.BatchSize, defaults.PhotoBatchSize,
                defaults.MaxBatchesPerOrganization));
        Assert.True(PrivacyRetentionOptions.IsValid(defaults));
        foreach (var invalid in new Action<PrivacyRetentionOptions>[]
                 {
                     options => options.PollIntervalSeconds = 59,
                     options => options.PollIntervalSeconds = 3_601,
                     options => options.OrganizationPageSize = 0,
                     options => options.OrganizationPageSize = 1_001,
                     options => options.BatchSize = 0,
                     options => options.BatchSize = 1_001,
                     options => options.PhotoBatchSize = 101,
                     options => options.MaxBatchesPerOrganization = 101,
                 })
        {
            var options = new PrivacyRetentionOptions();
            invalid(options);
            Assert.False(PrivacyRetentionOptions.IsValid(options));
        }
    }

    [Fact]
    public void Enabling_the_job_requires_the_worker_connection_string()
    {
        using var provider = Composition(new Dictionary<string, string?> { ["PrivacyRetention:Enabled"] = "true" });
        var failure = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<PrivacyRetentionOptions>>().Value);
        Assert.Contains("ConnectionStrings:PaqueteriaWorker", failure.Message, StringComparison.Ordinal);

        using var bounded = Composition(new Dictionary<string, string?> { ["PrivacyRetention:BatchSize"] = "5000" });
        Assert.Throws<OptionsValidationException>(
            () => bounded.GetRequiredService<IOptions<PrivacyRetentionOptions>>().Value);
    }

    [Fact]
    public async Task The_worker_composition_registers_the_job_its_step_and_its_readiness_and_stays_idle_when_disabled()
    {
        await using var provider = Composition(new Dictionary<string, string?>
        {
            ["ConnectionStrings:PaqueteriaWorker"] = "Host=localhost;Database=unused;Username=unused;Password=unused",
        });

        var step = Assert.Single(provider.GetServices<IPrivacyRetentionStep>());
        Assert.Equal(("incidents_descriptions", 10), (step.Name, step.Order));
        Assert.Equal([PrivacyRetentionRules.IncidentClosed], step.Rules);
        var job = provider.GetRequiredService<PrivacyRetentionJob>();
        Assert.Equal(("privacy.retention", TimeSpan.FromHours(1)), (job.Name, job.Interval));
        Assert.IsType<PrivacyRetentionCycle>(provider.GetRequiredService<PrivacyRetentionCycle>());
        Assert.Contains(
            provider.GetServices<IHostedService>(),
            service => service.GetType().Name == "PrivacyRetentionHostedService");
        var registration = Assert.Single(
            provider.GetRequiredService<IOptions<HealthCheckServiceOptions>>().Value.Registrations,
            candidate => candidate.Name == "privacy_retention");
        Assert.Equal(["ready"], registration.Tags);

        // Disabled (the default), the hosted service schedules nothing and the readiness check needs no database.
        var hosted = provider.GetServices<IHostedService>().Single(service => service.GetType().Name == "PrivacyRetentionHostedService");
        await hosted.StartAsync(CancellationToken.None);
        await hosted.StopAsync(CancellationToken.None);
        var report = await provider.GetRequiredService<HealthCheckService>()
            .CheckHealthAsync(candidate => candidate.Name == "privacy_retention");
        Assert.Equal(HealthStatus.Healthy, report.Status);
    }

    [Fact]
    public async Task The_job_reports_drained_capped_and_failed_cycles_and_a_dry_run_with_records_due()
    {
        var organizations = Organizations(1);
        using var metrics = new MetricCollector();

        // Nothing due: drained.
        await Job(new PrivacyRetentionCounts(0, 2, 0, 0), dryRun: true).RunOnceAsync(CancellationToken.None);
        // Erasing, with work left: capped.
        await Job(new PrivacyRetentionCounts(3, 0, 2, 0), dryRun: false, capped: true).RunOnceAsync(CancellationToken.None);
        // A dry run that counts a record due ends failed so the OBS-002 job-failure alert sees it.
        var due = await Assert.ThrowsAsync<PrivacyRetentionCycleException>(() =>
            Job(new PrivacyRetentionCounts(4, 1, 0, 0), dryRun: true).RunOnceAsync(CancellationToken.None));
        Assert.Equal("DRY_RUN_RECORDS_DUE: 4", due.Message);
        // A failed step: failed, with the exception type only.
        var failed = await Assert.ThrowsAsync<PrivacyRetentionCycleException>(() =>
            Job(PrivacyRetentionCounts.None, dryRun: false, fail: true).RunOnceAsync(CancellationToken.None));
        Assert.Equal("PRIVACY_RETENTION_STEPS_FAILED: 1 (TimeoutException)", failed.Message);

        Assert.Equal(
            [("drained", 1L), ("capped", 1L), ("failed", 1L), ("failed", 1L)],
            metrics.Cycles);
        Assert.Equal(
            [
                ("a_step", "incident_closed", "upcoming_14d", 2L),
                ("a_step", "incident_closed", "due", 3L),
                ("a_step", "incident_closed", "erased", 2L),
                ("a_step", "incident_closed", "due", 4L),
                ("a_step", "incident_closed", "upcoming_14d", 1L),
                ("a_step", "incident_closed", "failed", 1L),
            ],
            metrics.Records);

        PrivacyRetentionJob Job(PrivacyRetentionCounts counts, bool dryRun, bool capped = false, bool fail = false)
        {
            var step = new FakeStep("a_step", 10, PrivacyRetentionRules.IncidentClosed, counts)
            {
                Capped = capped,
                FailFor = fail ? organizations[0] : null,
            };
            return new PrivacyRetentionJob(
                new PrivacyRetentionCycle(new FakeDiscovery(organizations), [step], new FixedTime(Now)),
                Options.Create(new PrivacyRetentionOptions { DryRun = dryRun }),
                metrics.Telemetry,
                NullLogger<PrivacyRetentionJob>.Instance);
        }
    }

    [Fact]
    public void The_audit_payload_carries_codes_and_counts_only_and_survives_the_redactor_intact()
    {
        var payload = PrivacyRetentionAuditPayload.Create(
            PrivacyRetentionRules.IncidentClosed,
            90,
            new DateTimeOffset(2026, 9, 27, 18, 4, 5, TimeSpan.Zero).AddTicks(1230),
            ["INCIDENT_DESCRIPTION"],
            new Dictionary<string, int> { ["incident_count"] = 2 });
        const string Expected =
            """{"decision":"RETENTION-DELETIONS","decision_date":"2026-12-26","rule":"INCIDENT_CLOSED","term_days":90,"clock_at":"2026-09-27T18:04:05.000123Z","erased":["INCIDENT_DESCRIPTION"],"incident_count":2}""";
        Assert.Equal(Expected, payload.GetRawText());
        // The redactor writes the keys in ordinal order and changes no value.
        Assert.Equal(
            """{"clock_at":"2026-09-27T18:04:05.000123Z","decision":"RETENTION-DELETIONS","decision_date":"2026-12-26","erased":["INCIDENT_DESCRIPTION"],"incident_count":2,"rule":"INCIDENT_CLOSED","term_days":90}""",
            new AuditPayloadRedactor().Redact(payload).Json);

        // A whole second has no fraction and is still a whole ISO timestamp.
        var whole = PrivacyRetentionAuditPayload.Create(
            PrivacyRetentionRules.IncidentClosed, 90, new DateTimeOffset(2026, 9, 27, 18, 4, 5, TimeSpan.Zero),
            ["INCIDENT_DESCRIPTION"], new Dictionary<string, int>());
        Assert.Equal("2026-09-27T18:04:05Z", whole.GetProperty("clock_at").GetString());
        var redactedWhole = new AuditPayloadRedactor().Redact(whole).Json;
        Assert.DoesNotContain(AuditPayloadRedactor.Replacement, redactedWhole, StringComparison.Ordinal);
        Assert.Contains("\"clock_at\":\"2026-09-27T18:04:05Z\"", redactedWhole, StringComparison.Ordinal);

        // The full decision id would not survive: the redactor reads its date as a phone number.
        Assert.Contains(
            AuditPayloadRedactor.Replacement,
            new AuditPayloadRedactor().Redact(JsonSerializer.SerializeToElement(new { decision = PrivacyRetentionTerms.DecisionId })).Json,
            StringComparison.Ordinal);

        Assert.Throws<ArgumentException>(() => PrivacyRetentionAuditPayload.Create(
            "UNKNOWN", 90, Now, ["INCIDENT_DESCRIPTION"], new Dictionary<string, int>()));
        Assert.Throws<ArgumentException>(() => PrivacyRetentionAuditPayload.Create(
            PrivacyRetentionRules.IncidentClosed, 90, Now, ["incident description"], new Dictionary<string, int>()));
        Assert.Throws<ArgumentException>(() => PrivacyRetentionAuditPayload.Create(
            PrivacyRetentionRules.IncidentClosed, 90, Now, ["INCIDENT_DESCRIPTION"], new Dictionary<string, int> { ["name"] = 1 }));
    }

    [Fact]
    public void The_incident_step_sql_reads_its_own_owner_checks_every_hold_and_writes_only_the_description_and_key()
    {
        Assert.Equal("incidents_descriptions", IncidentDescriptionRetentionStep.StepName);
        Assert.Equal("INCIDENT_DESCRIPTION", IncidentDescriptionRetentionStep.ErasedCode);
        var predicate = IncidentDescriptionRetentionStep.CandidatePredicate;
        foreach (var fragment in new[]
                 {
                     "i.owner_org_id=@org",
                     "i.status IN ('RESOLVED','REJECTED')",
                     "i.resolved_at IS NOT NULL",
                     "(i.description_ciphertext IS NOT NULL OR i.pii_key_version IS NOT NULL)",
                     "o.status<>'CLAIM_OPEN'",
                     "h.status IN ('OPEN','INVESTIGATING')",
                 })
        {
            Assert.Contains(fragment, predicate, StringComparison.Ordinal);
        }

        Assert.Contains("FOR SHARE OF o", IncidentDescriptionRetentionStep.LockOrdersSql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY o.id", IncidentDescriptionRetentionStep.LockOrdersSql, StringComparison.Ordinal);
        var erase = IncidentDescriptionRetentionStep.EraseSql;
        Assert.Contains("UPDATE incidents.incidents i", erase, StringComparison.Ordinal);
        Assert.Contains("SET description_ciphertext=NULL,pii_key_version=NULL", erase, StringComparison.Ordinal);
        Assert.Contains(predicate, erase, StringComparison.Ordinal);
        Assert.Contains("i.resolved_at <= @due_cutoff", erase, StringComparison.Ordinal);
        Assert.Contains("RETURNING i.order_id,i.resolved_at", erase, StringComparison.Ordinal);
        Assert.Equal(1, Occurrences(erase, "UPDATE "));
        foreach (var sql in new[]
                 {
                     IncidentDescriptionRetentionStep.CountSql,
                     IncidentDescriptionRetentionStep.SelectOrdersSql,
                     IncidentDescriptionRetentionStep.LockOrdersSql,
                     erase,
                 })
        {
            // The clock is the cycle's, never the database's, and the description is never read.
            Assert.DoesNotContain("now()", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("clock_timestamp", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("interval", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SELECT i.description_ciphertext", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(0, Occurrences(IncidentDescriptionRetentionStep.CountSql, "UPDATE "));
        Assert.Equal(0, Occurrences(IncidentDescriptionRetentionStep.SelectOrdersSql, "UPDATE "));
    }

    private static int Occurrences(string text, string fragment) =>
        (text.Length - text.Replace(fragment, string.Empty, StringComparison.Ordinal).Length) / fragment.Length;

    private static ServiceProvider Composition(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<IConfiguration>(configuration);
        services.AddPrivacyRetention(configuration);
        services.AddIncidentsPrivacyRetention(configuration);
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
    }

    /// <summary>Identifiers in PostgreSQL uuid order (big-endian bytes), as the discovery function returns them.</summary>
    private static Guid[] Organizations(int count) =>
        Enumerable.Range(1, count)
            .Select(index => new Guid(
                [(byte)index, 0, 0, 0, 0, 0, 0x40, 0, 0x80, 0, 0, 0, 0, 0, 0, (byte)(255 - index)],
                bigEndian: true))
            .ToArray();

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class FakeDiscovery(Guid[] organizations) : IPrivacyRetentionOrganizationDiscovery
    {
        public List<(Guid? After, int Limit)> Calls { get; } = [];

        public Guid[]? Override { get; init; }

        public Queue<Guid[]> Pages { get; } = new();

        public Task<IReadOnlyList<Guid>> ListAsync(Guid? afterOrganizationId, int limit, CancellationToken cancellationToken)
        {
            Calls.Add((afterOrganizationId, limit));
            if (Override is not null)
            {
                return Task.FromResult<IReadOnlyList<Guid>>(Override);
            }

            if (Pages.Count > 0)
            {
                return Task.FromResult<IReadOnlyList<Guid>>(Pages.Dequeue());
            }

            var start = afterOrganizationId is { } after ? Array.IndexOf(organizations, after) + 1 : 0;
            return Task.FromResult<IReadOnlyList<Guid>>(organizations.Skip(start).Take(limit).ToArray());
        }
    }

    private sealed class FakeStep(string name, int order, string rule, PrivacyRetentionCounts counts) : IPrivacyRetentionStep
    {
        public List<string>? Log { get; init; }

        public string Name => name;

        public int Order => order;

        public IReadOnlyList<string> Rules { get; } = [rule];

        public List<PrivacyRetentionStepRequest> Requests { get; } = [];

        public Guid? FailFor { get; init; }

        public string? ResultRule { get; init; }

        public bool Capped { get; init; }

        public Action? OnRun { get; init; }

        public Task<PrivacyRetentionStepResult> RunAsync(PrivacyRetentionStepRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Log?.Add($"{name}:{request.OrganizationId}");
            OnRun?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            if (request.OrganizationId == FailFor)
            {
                throw new TimeoutException("synthetic");
            }

            return Task.FromResult(PrivacyRetentionStepResult.For(ResultRule ?? rule, counts, Capped));
        }
    }

    /// <summary>Listens to the job's own meter only, so tests running in parallel cannot add to its counts.</summary>
    private sealed class MetricCollector : IDisposable
    {
        private readonly MeterListener _listener = new();

        public MetricCollector()
        {
            Telemetry = new PrivacyRetentionTelemetry();
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == PrivacyRetentionTelemetry.MeterName && ReferenceEquals(instrument.Meter, Telemetry.Meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                var map = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var tag in tags)
                {
                    map[tag.Key] = tag.Value?.ToString() ?? string.Empty;
                }

                if (instrument.Name == "privacy.retention.cycles")
                {
                    Assert.Equal(["outcome"], map.Keys);
                    Cycles.Add((map["outcome"], value));
                }
                else
                {
                    Assert.Equal(["outcome", "rule", "step"], map.Keys.Order(StringComparer.Ordinal));
                    Records.Add((map["step"], map["rule"], map["outcome"], value));
                }
            });
            _listener.Start();
        }

        public PrivacyRetentionTelemetry Telemetry { get; }

        public List<(string Outcome, long Value)> Cycles { get; } = [];

        public List<(string Step, string Rule, string Outcome, long Value)> Records { get; } = [];

        public void Dispose()
        {
            _listener.Dispose();
            Telemetry.Dispose();
        }
    }
}
