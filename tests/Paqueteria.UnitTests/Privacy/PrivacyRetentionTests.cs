using System.Diagnostics.Metrics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Incidents.Infrastructure;
using Incidents.Infrastructure.Retention;
using Locations.Infrastructure.Retention;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orders.Infrastructure;
using Orders.Infrastructure.Persistence;
using Orders.Infrastructure.Retention;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Application.Scheduling;
using Paqueteria.Infrastructure.Privacy.Retention;
using Paqueteria.UnitTests.Operations;
using Pricing.Infrastructure.Retention;

namespace Paqueteria.UnitTests.Privacy;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006): the terms, the cycle (discovery paging, step order, failures and
/// validation), the job outcomes (DRY_RUN_RECORDS_DUE and PRIVACY_RETENTION_RECORDS_SKIPPED), the settings, the audit
/// payload, the Worker composition, the shared clock SQL and the SQL of the incidents_descriptions, locations_contacts,
/// pricing_quote_fingerprints and orders_transition_reasons steps. Whether a record is due is decided in SQL and tested
/// against PostgreSQL.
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
    public async Task The_worker_composition_registers_the_job_its_steps_and_its_readiness_and_stays_idle_when_disabled()
    {
        await using var provider = Composition(new Dictionary<string, string?>
        {
            ["ConnectionStrings:PaqueteriaWorker"] = "Host=localhost;Database=unused;Username=unused;Password=unused",
        });

        var steps = provider.GetServices<IPrivacyRetentionStep>().OrderBy(step => step.Order).ToArray();
        Assert.Equal(
            [("incidents_descriptions", 10), ("locations_contacts", 20), ("pricing_quote_fingerprints", 30)],
            steps.Select(step => (step.Name, step.Order)));
        Assert.Equal([PrivacyRetentionRules.IncidentClosed], steps[0].Rules);
        Assert.Equal(
            [
                PrivacyRetentionRules.ShipmentEnded, PrivacyRetentionRules.NoActivity, PrivacyRetentionRules.UnusedQuote,
                PrivacyRetentionRules.UnreferencedLocation,
            ],
            steps[1].Rules);
        Assert.Equal(
            [PrivacyRetentionRules.ShipmentEnded, PrivacyRetentionRules.NoActivity, PrivacyRetentionRules.UnusedQuote],
            steps[2].Rules);
        Assert.Equal(steps, provider.GetServices<IPrivacyRetentionStep>().Distinct());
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
    public async Task A_cycle_that_leaves_a_due_record_it_cannot_erase_ends_failed_with_the_skipped_count()
    {
        var organizations = Organizations(1);
        using var metrics = new MetricCollector();
        var step = new FakeStep(
            "a_step",
            10,
            PrivacyRetentionRules.UnreferencedLocation,
            new PrivacyRetentionCounts(3, 0, 2, 1));
        var job = new PrivacyRetentionJob(
            new PrivacyRetentionCycle(new FakeDiscovery(organizations), [step], new FixedTime(Now)),
            Options.Create(new PrivacyRetentionOptions { DryRun = false }),
            metrics.Telemetry,
            NullLogger<PrivacyRetentionJob>.Instance);

        var skipped = await Assert.ThrowsAsync<PrivacyRetentionCycleException>(() => job.RunOnceAsync(CancellationToken.None));
        Assert.Equal("PRIVACY_RETENTION_RECORDS_SKIPPED: 1", skipped.Message);
        Assert.Equal([("failed", 1L)], metrics.Cycles);
        Assert.Contains(("a_step", "unreferenced_location", "skipped", 1L), metrics.Records);
    }

    [Fact]
    public async Task The_job_logs_the_totals_each_step_and_rule_with_a_count_and_the_reason_of_a_failed_cycle()
    {
        // AI-08 OPS-006 part E: the pilot exports no metric while the OBS-003 export is off, so the console log carries
        // what the owner reviews in Log Analytics. Fixed step names, lower-case rule codes and counts only.
        var organizations = Organizations(1);
        using var metrics = new MetricCollector();
        var logger = new CapturingLogger<PrivacyRetentionJob>();
        var due = new FakeStep("a_step", 10, PrivacyRetentionRules.IncidentClosed, new PrivacyRetentionCounts(4, 1, 0, 0));
        var idle = new FakeStep("b_step", 20, PrivacyRetentionRules.ShipmentEnded, PrivacyRetentionCounts.None);
        var upcoming = new FakeStep("c_step", 30, PrivacyRetentionRules.UnreferencedLocation, new PrivacyRetentionCounts(0, 2, 0, 0));
        var job = new PrivacyRetentionJob(
            new PrivacyRetentionCycle(new FakeDiscovery(organizations), [upcoming, idle, due], new FixedTime(Now)),
            Options.Create(new PrivacyRetentionOptions { DryRun = true }),
            metrics.Telemetry,
            logger);

        var failure = await Assert.ThrowsAsync<PrivacyRetentionCycleException>(() => job.RunOnceAsync(CancellationToken.None));

        Assert.Equal("DRY_RUN_RECORDS_DUE: 4", failure.Message);
        Assert.Equal(
            [
                (LogLevel.Warning, "Privacy retention cycle failed (dry run True): due 4, upcoming 3, erased 0, skipped 0, failed 0 over 1 visited."),
                (LogLevel.Warning, "Privacy retention step a_step rule incident_closed (dry run True): due 4, upcoming 1, erased 0, skipped 0, failed 0."),
                (LogLevel.Information, "Privacy retention step c_step rule unreferenced_location (dry run True): due 0, upcoming 2, erased 0, skipped 0, failed 0."),
                (LogLevel.Warning, "Privacy retention cycle failed: DRY_RUN_RECORDS_DUE: 4."),
            ],
            logger.Entries.Select(entry => (entry.Level, entry.Message)));
        var step = logger.Entries.ElementAt(1).Values;
        Assert.Equal(
            ["DryRun", "Due", "Erased", "Failed", "Rule", "Skipped", "Step", "Upcoming", "{OriginalFormat}"],
            step.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("a_step", step["Step"]);
        Assert.Equal("incident_closed", step["Rule"]);
        Assert.Equal(4, step["Due"]);
        Assert.Equal("DRY_RUN_RECORDS_DUE: 4", logger.Entries.Last().Values["Reason"]);
    }

    [Fact]
    public async Task The_job_logs_a_failed_step_under_each_rule_and_a_cycle_that_could_not_run_by_error_class()
    {
        var organizations = Organizations(1);
        using var metrics = new MetricCollector();
        var logger = new CapturingLogger<PrivacyRetentionJob>();
        var failing = new FakeStep("a_step", 10, PrivacyRetentionRules.IncidentClosed, PrivacyRetentionCounts.None)
        {
            FailFor = organizations[0],
        };
        var failed = await Assert.ThrowsAsync<PrivacyRetentionCycleException>(() => new PrivacyRetentionJob(
                new PrivacyRetentionCycle(new FakeDiscovery(organizations), [failing], new FixedTime(Now)),
                Options.Create(new PrivacyRetentionOptions { DryRun = false }),
                metrics.Telemetry,
                logger)
            .RunOnceAsync(CancellationToken.None));
        Assert.Equal("PRIVACY_RETENTION_STEPS_FAILED: 1 (TimeoutException)", failed.Message);
        Assert.Equal(
            [
                (LogLevel.Warning, "Privacy retention cycle failed (dry run False): due 0, upcoming 0, erased 0, skipped 0, failed 1 over 1 visited."),
                (LogLevel.Warning, "Privacy retention step a_step rule incident_closed (dry run False): due 0, upcoming 0, erased 0, skipped 0, failed 1."),
                (LogLevel.Warning, "Privacy retention cycle failed: PRIVACY_RETENTION_STEPS_FAILED: 1 (TimeoutException)."),
            ],
            logger.Entries.Select(entry => (entry.Level, entry.Message)));

        // A discovery page out of contract: the cycle cannot run, so only the exception type is logged.
        var unreachable = new CapturingLogger<PrivacyRetentionJob>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new PrivacyRetentionJob(
                new PrivacyRetentionCycle(new FakeDiscovery(organizations) { Override = [Guid.Empty] }, [failing], new FixedTime(Now)),
                Options.Create(new PrivacyRetentionOptions()),
                metrics.Telemetry,
                unreachable)
            .RunOnceAsync(CancellationToken.None));
        var entry = Assert.Single(unreachable.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Equal("Privacy retention cycle could not run: InvalidOperationException.", entry.Message);

        // Nothing due, upcoming, erased, skipped or failed: no line at all.
        var quiet = new CapturingLogger<PrivacyRetentionJob>();
        await new PrivacyRetentionJob(
                new PrivacyRetentionCycle(
                    new FakeDiscovery(organizations),
                    [new FakeStep("a_step", 10, PrivacyRetentionRules.IncidentClosed, PrivacyRetentionCounts.None)],
                    new FixedTime(Now)),
                Options.Create(new PrivacyRetentionOptions()),
                metrics.Telemetry,
                quiet)
            .RunOnceAsync(CancellationToken.None);
        Assert.Empty(quiet.Entries);
    }

    [Fact]
    public void The_shared_clock_sql_is_the_AI24_clock_and_hold_text()
    {
        Assert.Equal(
            "(o.status IN ('CLAIM_RESOLVED','RETURNED','CANCELLED') OR (o.status='CLOSED' AND o.finalized_at IS NOT NULL))",
            PrivacyRetentionClockSql.OrderEnded);
        Assert.Equal(
            """
            GREATEST(o.updated_at,o.finalized_at,(
              SELECT max(GREATEST(clock_incident.created_at,clock_incident.resolved_at))
              FROM incidents.incidents clock_incident
              WHERE clock_incident.order_id=o.id))
            """,
            PrivacyRetentionClockSql.OrderContactClock);
        Assert.Equal(
            """
            (o.status='CLAIM_OPEN' OR EXISTS (
              SELECT 1 FROM incidents.incidents hold_incident
              WHERE hold_incident.order_id=o.id AND hold_incident.status IN ('OPEN','INVESTIGATING')))
            """,
            PrivacyRetentionClockSql.OrderHeld);
        foreach (var sql in new[]
                 {
                     PrivacyRetentionClockSql.OrderEnded, PrivacyRetentionClockSql.OrderContactClock,
                     PrivacyRetentionClockSql.OrderHeld,
                 })
        {
            Assert.DoesNotContain("now()", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("@", sql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_locations_step_sql_uses_the_shared_clocks_locks_in_order_and_erases_every_contact_value()
    {
        Assert.Equal("locations_contacts", LocationContactRetentionStep.StepName);
        Assert.Equal(
            ["DESTINATION_CONTACT", "LOCATION_CONTACT", "ORIGIN_CONTACT"],
            new[]
            {
                LocationContactRetentionStep.OriginCode, LocationContactRetentionStep.DestinationCode,
                LocationContactRetentionStep.LocationCode,
            }.Order(StringComparer.Ordinal));
        Assert.Equal("location_count", LocationContactRetentionStep.CountName);
        foreach (var sql in new[]
                 {
                     LocationContactRetentionStep.CountSql, LocationContactRetentionStep.SelectLocationsSql,
                     LocationContactRetentionStep.EraseSql,
                 })
        {
            Assert.Contains("l.owner_org_id=@org AND l.pii_erased_at IS NULL", sql, StringComparison.Ordinal);
            Assert.Contains(PrivacyRetentionClockSql.OrderEnded + " AS ended", sql, StringComparison.Ordinal);
            Assert.Contains(PrivacyRetentionClockSql.OrderContactClock + " AS clock_at", sql, StringComparison.Ordinal);
            Assert.Contains(PrivacyRetentionClockSql.OrderHeld + " AS held", sql, StringComparison.Ordinal);
            Assert.Contains("NOT EXISTS (SELECT 1 FROM orders.orders used WHERE used.quote_id=q.id)", sql, StringComparison.Ordinal);
            Assert.Contains("COALESCE(max(u.clock_at),c.created_at) AS clock_at", sql, StringComparison.Ordinal);
            Assert.Contains("NOT s.held AND s.clock_at <= @due_cutoff", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("location_filter", sql, StringComparison.Ordinal);
        }

        Assert.Contains("AND l.id = ANY(@locations)", LocationContactRetentionStep.EraseSql, StringComparison.Ordinal);
        Assert.Contains("count(*) FILTER (WHERE NOT s.held AND s.clock_at <= @due_cutoff AND NOT s.erasable)", LocationContactRetentionStep.CountSql, StringComparison.Ordinal);
        Assert.Contains("s.clock_at > @due_cutoff AND s.clock_at <= @upcoming_cutoff", LocationContactRetentionStep.CountSql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY s.id", LocationContactRetentionStep.SelectLocationsSql, StringComparison.Ordinal);
        Assert.Contains("FOR SHARE OF q", LocationContactRetentionStep.LockQuotesSql, StringComparison.Ordinal);
        Assert.Contains("FOR SHARE OF o", LocationContactRetentionStep.LockOrdersSql, StringComparison.Ordinal);
        Assert.Contains("FOR UPDATE OF l", LocationContactRetentionStep.LockLocationsSql, StringComparison.Ordinal);
        foreach (var lockSql in new[]
                 {
                     LocationContactRetentionStep.LockQuotesSql, LocationContactRetentionStep.LockOrdersSql,
                     LocationContactRetentionStep.LockLocationsSql,
                 })
        {
            Assert.Contains("owner_org_id=@org", lockSql, StringComparison.Ordinal);
            Assert.Contains("ORDER BY", lockSql, StringComparison.Ordinal);
        }

        var erase = LocationContactRetentionStep.EraseSql;
        Assert.Contains(
            """
            SET address_ciphertext=NULL,contact_name_ciphertext=NULL,phone_ciphertext=NULL,email_ciphertext=NULL,
                notice_phone_ciphertext=NULL,notice_email_ciphertext=NULL,notice_key_version=NULL,pii_key_version=NULL,
                address_summary=@erased_summary,
            """,
            erase,
            StringComparison.Ordinal);
        Assert.Contains("public.ST_PointOnSurface(z.polygon) FROM locations.operating_zones z WHERE z.id=l.operating_zone_id", erase, StringComparison.Ordinal);
        Assert.Contains("public.ST_PointOnSurface(a.polygon) FROM locations.service_areas a WHERE a.id=l.service_area_id", erase, StringComparison.Ordinal);
        Assert.Contains("pii_erased_at=@erased_at", erase, StringComparison.Ordinal);
        Assert.Contains("AND NOT s.held AND s.clock_at <= @due_cutoff AND s.erasable", erase, StringComparison.Ordinal);
        Assert.Contains("RETURNING l.id,s.rule,s.clock_at", erase, StringComparison.Ordinal);
        Assert.Equal(1, Occurrences(erase, "UPDATE "));
        Assert.DoesNotContain("city_id=", erase, StringComparison.Ordinal);
        Assert.DoesNotContain("service_area_id=@", erase, StringComparison.Ordinal);
        Assert.DoesNotContain("operating_zone_id=@", erase, StringComparison.Ordinal);
        Assert.Contains(PrivacyRetentionClockSql.OrderContactClock, LocationContactRetentionStep.RecordsSql, StringComparison.Ordinal);
        Assert.Contains("'UNUSED_QUOTE',q.created_at", LocationContactRetentionStep.RecordsSql, StringComparison.Ordinal);
        foreach (var sql in new[]
                 {
                     LocationContactRetentionStep.CountSql, LocationContactRetentionStep.SelectLocationsSql,
                     LocationContactRetentionStep.LockQuotesSql, LocationContactRetentionStep.LockOrdersSql,
                     LocationContactRetentionStep.LockLocationsSql, erase, LocationContactRetentionStep.RecordsSql,
                 })
        {
            // The clock is the cycle's, never the database's; no contact value is ever selected; nothing is deleted.
            Assert.DoesNotContain("now()", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("clock_timestamp", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("interval", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SELECT l.address_ciphertext", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("l.phone_ciphertext,", sql, StringComparison.Ordinal);
        }

        foreach (var readOnly in new[]
                 {
                     LocationContactRetentionStep.CountSql, LocationContactRetentionStep.SelectLocationsSql,
                     LocationContactRetentionStep.RecordsSql,
                 })
        {
            Assert.Equal(0, Occurrences(readOnly, "UPDATE "));
        }
    }

    [Fact]
    public void The_pricing_step_sql_replaces_only_the_fingerprint_of_a_quote_whose_two_locations_are_erased()
    {
        Assert.Equal("pricing_quote_fingerprints", QuoteFingerprintRetentionStep.StepName);
        Assert.Equal(new byte[32], QuoteFingerprintRetentionStep.ErasedInputHash.ToArray());
        foreach (var sql in new[]
                 {
                     QuoteFingerprintRetentionStep.CountSql, QuoteFingerprintRetentionStep.SelectQuotesSql,
                     QuoteFingerprintRetentionStep.EraseSql,
                 })
        {
            Assert.Contains("q.owner_org_id=@org AND q.input_hash <> @erased_hash", sql, StringComparison.Ordinal);
            Assert.Contains("origin.id=q.origin_location_id AND origin.pii_erased_at IS NOT NULL", sql, StringComparison.Ordinal);
            Assert.Contains("destination.id=q.destination_location_id AND destination.pii_erased_at IS NOT NULL", sql, StringComparison.Ordinal);
            Assert.Contains("WHEN " + PrivacyRetentionClockSql.OrderEnded + " THEN 'SHIPMENT_ENDED'", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("quote_filter", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("now()", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Contains("FOR UPDATE OF q", QuoteFingerprintRetentionStep.LockQuotesSql, StringComparison.Ordinal);
        Assert.Contains("FOR SHARE OF o", QuoteFingerprintRetentionStep.LockOrdersSql, StringComparison.Ordinal);
        var erase = QuoteFingerprintRetentionStep.EraseSql;
        Assert.Contains("AND q.id = ANY(@quotes)", erase, StringComparison.Ordinal);
        Assert.Contains("UPDATE pricing.quotes q", erase, StringComparison.Ordinal);
        Assert.Contains("SET input_hash=@erased_hash", erase, StringComparison.Ordinal);
        Assert.Contains("RETURNING q.id,c.rule", erase, StringComparison.Ordinal);
        Assert.Equal(1, Occurrences(erase, "UPDATE "));
        Assert.Equal(1, Occurrences(erase, "SET "));
        Assert.Equal(0, Occurrences(QuoteFingerprintRetentionStep.CountSql, "UPDATE "));
        Assert.Equal(0, Occurrences(QuoteFingerprintRetentionStep.SelectQuotesSql, "UPDATE "));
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
    public void The_incident_step_sql_reads_its_own_owner_checks_every_hold_and_writes_only_the_description_reason_and_keys()
    {
        Assert.Equal("incidents_descriptions", IncidentDescriptionRetentionStep.StepName);
        Assert.Equal("INCIDENT_DESCRIPTION", IncidentDescriptionRetentionStep.ErasedCode);
        // INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26: the reason is erased by the same step and statement.
        Assert.Equal("INCIDENT_RESOLUTION_REASON", IncidentDescriptionRetentionStep.ResolutionReasonErasedCode);
        var predicate = IncidentDescriptionRetentionStep.CandidatePredicate;
        foreach (var fragment in new[]
                 {
                     "i.owner_org_id=@org",
                     "i.status IN ('RESOLVED','REJECTED')",
                     "i.resolved_at IS NOT NULL",
                     "(i.description_ciphertext IS NOT NULL OR i.pii_key_version IS NOT NULL\n" +
                     "    OR i.resolution_reason_ciphertext IS NOT NULL OR i.resolution_reason_pii_key_version IS NOT NULL)",
                     // The holds are the shared AI-24 text, negated.
                     "AND NOT " + PrivacyRetentionClockSql.OrderHeld,
                 })
        {
            Assert.Contains(fragment, predicate, StringComparison.Ordinal);
        }

        Assert.Contains("FOR SHARE OF o", IncidentDescriptionRetentionStep.LockOrdersSql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY o.id", IncidentDescriptionRetentionStep.LockOrdersSql, StringComparison.Ordinal);
        var erase = IncidentDescriptionRetentionStep.EraseSql;
        Assert.Contains("UPDATE incidents.incidents i", erase, StringComparison.Ordinal);
        Assert.Contains(
            "SET description_ciphertext=NULL,pii_key_version=NULL,\n" +
            "    resolution_reason_ciphertext=NULL,resolution_reason_pii_key_version=NULL\n",
            erase,
            StringComparison.Ordinal);
        Assert.Contains(predicate, erase, StringComparison.Ordinal);
        Assert.Contains("i.resolved_at <= @due_cutoff", erase, StringComparison.Ordinal);
        Assert.Contains(
            "RETURNING i.order_id,i.resolved_at,\n" +
            "  (old.description_ciphertext IS NOT NULL OR old.pii_key_version IS NOT NULL),\n" +
            "  (old.resolution_reason_ciphertext IS NOT NULL OR old.resolution_reason_pii_key_version IS NOT NULL);",
            erase,
            StringComparison.Ordinal);
        // The previous values are read only for whether they were present, never returned.
        Assert.Equal(4, Occurrences(erase, "old."));
        Assert.All(
            Regex.Matches(erase, @"old\.[a-z_]+(?<present> IS NOT NULL)?").Cast<Match>(),
            match => Assert.True(match.Groups["present"].Success, match.Value));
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
            Assert.DoesNotContain("SELECT i.resolution_reason_ciphertext", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
        }

        Assert.Equal(0, Occurrences(IncidentDescriptionRetentionStep.CountSql, "UPDATE "));
        Assert.Equal(0, Occurrences(IncidentDescriptionRetentionStep.SelectOrdersSql, "UPDATE "));
    }

    [Fact]
    public void The_incident_step_audit_names_only_what_the_erased_incidents_held()
    {
        var early = new DateTimeOffset(2026, 9, 1, 8, 0, 0, TimeSpan.Zero);
        var late = early.AddDays(3);
        var descriptionOnly = new IncidentDescriptionRetentionStep.ErasedIncidents(1, late, Description: true, ResolutionReason: false);
        var both = new IncidentDescriptionRetentionStep.ErasedIncidents(1, early, Description: true, ResolutionReason: true);
        var reasonOnly = new IncidentDescriptionRetentionStep.ErasedIncidents(1, early, Description: false, ResolutionReason: true);

        // An incident closed before INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26 holds no reason.
        Assert.Equal(["INCIDENT_DESCRIPTION"], descriptionOnly.Codes());
        Assert.Equal(["INCIDENT_DESCRIPTION", "INCIDENT_RESOLUTION_REASON"], both.Codes());
        Assert.Equal(["INCIDENT_RESOLUTION_REASON"], reasonOnly.Codes());

        // One order's incidents add up: the count, the latest resolved_at as the clock, and every kind erased.
        var order = descriptionOnly.Add(reasonOnly);
        Assert.Equal(2, order.Count);
        Assert.Equal(late, order.Clock);
        Assert.Equal(["INCIDENT_DESCRIPTION", "INCIDENT_RESOLUTION_REASON"], order.Codes());
        Assert.Empty(new IncidentDescriptionRetentionStep.ErasedIncidents(1, early, false, false).Codes());

        var payload = PrivacyRetentionAuditPayload.Create(
            PrivacyRetentionRules.IncidentClosed,
            PrivacyRetentionTerms.IncidentDescriptionDays,
            order.Clock,
            order.Codes(),
            new Dictionary<string, int>(StringComparer.Ordinal) { ["incident_count"] = order.Count });
        Assert.Equal(
            """{"clock_at":"2026-09-04T08:00:00Z","decision":"RETENTION-DELETIONS","decision_date":"2026-12-26","erased":["INCIDENT_DESCRIPTION","INCIDENT_RESOLUTION_REASON"],"incident_count":2,"rule":"INCIDENT_CLOSED","term_days":90}""",
            new AuditPayloadRedactor().Redact(payload).Json);
        // An empty list never reaches the audit: the payload refuses it.
        Assert.Throws<ArgumentException>(() => PrivacyRetentionAuditPayload.Create(
            PrivacyRetentionRules.IncidentClosed, 90, early, Array.Empty<string>(), new Dictionary<string, int>()));
    }

    [Fact]
    public void The_transition_reason_step_sql_reads_only_the_ids_uses_the_shared_clock_and_deletes_with_the_predicate_again()
    {
        // ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (AI-08 OPS-006 part H).
        Assert.Equal("orders_transition_reasons", OrderTransitionReasonRetentionStep.StepName);
        Assert.Equal("TRANSITION_REASON", OrderTransitionReasonRetentionStep.ErasedCode);
        Assert.Equal("reason_count", OrderTransitionReasonRetentionStep.CountName);
        Assert.Equal("privacy.retention.transition_reasons_erased", PrivacyRetentionAuditActions.TransitionReasonsErased);
        Assert.Equal(
            [PrivacyRetentionRules.ShipmentEnded, PrivacyRetentionRules.NoActivity],
            OrderTransitionReasonRetentionStep.StepRules);
        var delete = OrderTransitionReasonRetentionStep.DeleteSql;
        foreach (var sql in new[]
                 {
                     OrderTransitionReasonRetentionStep.CountSql, OrderTransitionReasonRetentionStep.SelectOrdersSql, delete,
                 })
        {
            // The clock and holds of locations_contacts: the shared AI-24 text, read for the owner's orders only.
            Assert.Contains("FROM orders.order_transition_reasons r\n  WHERE r.owner_org_id=@org", sql, StringComparison.Ordinal);
            Assert.Contains("JOIN orders.orders o ON o.id=ro.order_id AND o.owner_org_id=@org", sql, StringComparison.Ordinal);
            Assert.Contains(
                "CASE WHEN " + PrivacyRetentionClockSql.OrderEnded + " THEN 'SHIPMENT_ENDED' ELSE 'NO_ACTIVITY' END AS rule",
                sql,
                StringComparison.Ordinal);
            Assert.Contains(PrivacyRetentionClockSql.OrderContactClock + " AS clock_at", sql, StringComparison.Ordinal);
            Assert.Contains(PrivacyRetentionClockSql.OrderHeld + " AS held", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("order_filter", sql, StringComparison.Ordinal);
        }

        Assert.Contains("FILTER (WHERE NOT s.held AND s.clock_at <= @due_cutoff)", OrderTransitionReasonRetentionStep.CountSql, StringComparison.Ordinal);
        Assert.Contains(
            "WHERE NOT s.held AND s.clock_at > @due_cutoff AND s.clock_at <= @upcoming_cutoff",
            OrderTransitionReasonRetentionStep.CountSql,
            StringComparison.Ordinal);
        Assert.Contains("ORDER BY s.id\nLIMIT @limit;", OrderTransitionReasonRetentionStep.SelectOrdersSql, StringComparison.Ordinal);
        var lockSql = OrderTransitionReasonRetentionStep.LockOrdersSql;
        Assert.Contains("o.owner_org_id=@org AND o.id = ANY(@orders)", lockSql, StringComparison.Ordinal);
        Assert.Contains("ORDER BY o.id\nFOR SHARE OF o;", lockSql, StringComparison.Ordinal);

        // One statement deletes, with the order filter, the whole predicate again and the order of each deleted row.
        Assert.Contains("WHERE r.owner_org_id=@org AND r.order_id = ANY(@orders)", delete, StringComparison.Ordinal);
        Assert.Contains(
            "DELETE FROM orders.order_transition_reasons r\nUSING order_state s\nWHERE r.order_id=s.id AND r.owner_org_id=@org\n" +
            "  AND NOT s.held AND s.clock_at <= @due_cutoff\nRETURNING r.order_id,s.rule,s.clock_at;",
            delete,
            StringComparison.Ordinal);
        Assert.Equal(1, Occurrences(delete, "DELETE "));
        foreach (var sql in new[]
                 {
                     OrderTransitionReasonRetentionStep.CountSql, OrderTransitionReasonRetentionStep.SelectOrdersSql,
                     lockSql, delete,
                 })
        {
            // The clock is the cycle's, never the database's; the Worker names only the columns it may read.
            Assert.DoesNotContain("now()", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("clock_timestamp", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("interval", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ciphertext", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("key_version", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("UPDATE ", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("r.*", sql, StringComparison.Ordinal);
            Assert.All(
                Regex.Matches(sql, @"\br\.([a-z_]+)").Select(match => match.Groups[1].Value),
                column => Assert.Contains(column, new[] { "order_id", "owner_org_id" }));
        }

        foreach (var readOnly in new[]
                 {
                     OrderTransitionReasonRetentionStep.CountSql, OrderTransitionReasonRetentionStep.SelectOrdersSql, lockSql,
                 })
        {
            Assert.DoesNotContain("DELETE", readOnly, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void The_transition_reason_step_reuses_the_worker_orders_composition_and_is_refused_without_it()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:PaqueteriaWorker"] = "Host=127.0.0.1;Port=1;Database=ops006;Username=unused;Password=unused",
            })
            .Build();

        var bare = new ServiceCollection();
        var refused = Assert.Throws<InvalidOperationException>(() => bare.AddOrdersPrivacyRetention(configuration));
        Assert.Equal("AddOrdersPrivacyRetention requires AddOrdersAutoClose first.", refused.Message);
        Assert.DoesNotContain(bare, descriptor => descriptor.ServiceType == typeof(IPrivacyRetentionStep));

        var worker = new ServiceCollection().AddLogging().AddSingleton<IConfiguration>(configuration);
        worker.AddOrdersAutoClose(configuration);
        var contexts = worker.Count(descriptor => descriptor.ServiceType == typeof(OrdersDbContext));
        worker.AddPrivacyRetention(configuration);
        worker.AddOrdersPrivacyRetention(configuration);
        worker.AddOrdersPrivacyRetention(configuration);
        var registration = Assert.Single(worker, descriptor => descriptor.ServiceType == typeof(IPrivacyRetentionStep));
        Assert.Equal(typeof(OrderTransitionReasonRetentionStep), registration.ImplementationType);
        Assert.Equal(ServiceLifetime.Singleton, registration.Lifetime);
        // The Worker keeps the one Orders context of AddOrdersAutoClose.
        Assert.Equal(contexts, worker.Count(descriptor => descriptor.ServiceType == typeof(OrdersDbContext)));

        using var provider = worker.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        var step = Assert.Single(provider.GetServices<IPrivacyRetentionStep>());
        Assert.Equal(("orders_transition_reasons", 50), (step.Name, step.Order));
        Assert.Equal([PrivacyRetentionRules.ShipmentEnded, PrivacyRetentionRules.NoActivity], step.Rules);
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
        services.AddLocationsPrivacyRetention(configuration);
        services.AddPricingPrivacyRetention(configuration);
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
