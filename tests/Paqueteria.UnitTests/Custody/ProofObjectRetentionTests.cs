using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Net;
using System.Runtime.CompilerServices;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Custody.Application.ProofUploads;
using Custody.Domain;
using Custody.Infrastructure;
using Custody.Infrastructure.Persistence;
using Custody.Infrastructure.Proofs;
using Custody.Infrastructure.ProofStorage;
using Custody.Infrastructure.Retention;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Paqueteria.Application;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Privacy.Retention;
using Paqueteria.Infrastructure;
using Paqueteria.Infrastructure.Observability;
using Paqueteria.Infrastructure.Privacy.Retention;
using Paqueteria.Infrastructure.Tenancy;

namespace Paqueteria.UnitTests.Custody;

/// <summary>
/// RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part D) without a database or a cloud store: the order-scoped object
/// keys the photo step may delete, the Blob adapter's listing and deletion of one order's objects (a missing container
/// never reads as "already deleted"), the 7-day quarantine deletion inside the POD-001 validation pass (X10, telemetry
/// only), the step's SQL shape and its Worker-only composition.
/// </summary>
public sealed class ProofObjectRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Order = Guid.Parse("66666666-6666-6666-6666-666666666666");

    [Fact]
    public void Only_a_direct_child_of_the_two_order_prefixes_is_an_order_object()
    {
        var session = Guid.NewGuid();
        Assert.Equal(
            [$"proofs/{Owner:D}/{Order:D}/", $"quarantine/{Owner:D}/{Order:D}/"],
            ProofObjectKeys.OrderPrefixes(Owner, Order));
        Assert.True(ProofObjectKeys.IsOrderObject(Owner, Order, ProofObjectKeys.Final(Owner, Order, session)));
        Assert.True(ProofObjectKeys.IsOrderObject(Owner, Order, ProofObjectKeys.Quarantine(Owner, Order, session)));
        var otherOrder = Guid.Parse("66666666-6666-6666-6666-666666666667");
        foreach (var key in new string?[]
                 {
                     null,
                     string.Empty,
                     $"proofs/{Owner:D}/{Order:D}/",
                     $"proofs/{Owner:D}/{Order:D}/{session:D}/nested",
                     $"proofs/{Owner:D}/{Order:D}",
                     $"proofs/{Owner:D}/{Order:D}0/{session:D}",
                     ProofObjectKeys.Final(Owner, otherOrder, session),
                     ProofObjectKeys.Final(Guid.NewGuid(), Order, session),
                     $"PROOFS/{Owner:D}/{Order:D}/{session:D}",
                     $"other/{Owner:D}/{Order:D}/{session:D}",
                 })
        {
            Assert.False(ProofObjectKeys.IsOrderObject(Owner, Order, key));
        }
    }

    [Fact]
    public async Task The_blob_adapter_lists_and_deletes_only_the_objects_of_one_order_and_reports_an_absent_one()
    {
        var gateway = new InMemoryProofBlobGateway();
        var final = ProofObjectKeys.Final(Owner, Order, Guid.NewGuid());
        var quarantine = ProofObjectKeys.Quarantine(Owner, Order, Guid.NewGuid());
        var nested = $"proofs/{Owner:D}/{Order:D}/{Guid.NewGuid():D}/nested";
        var lookalike = $"proofs/{Owner:D}/{Order:D}0/{Guid.NewGuid():D}";
        var otherOwner = ProofObjectKeys.Final(Guid.NewGuid(), Order, Guid.NewGuid());
        foreach (var name in new[] { final, quarantine, nested, lookalike, otherOwner })
        {
            gateway.PutRaw(name, Now);
        }

        var storage = new AzureBlobProofObjectStorage(
            gateway, Options.Create(new ProofStorageOptions()), new FixedTime(Now), signsUrls: false);

        var listed = new List<string>();
        await foreach (var key in storage.ListOrderObjectKeysAsync(Owner, Order, default))
        {
            listed.Add(key);
        }

        // The promoted proofs first, then any quarantine leftover.
        Assert.Equal([final, quarantine], listed);
        Assert.Equal(ProofObjectDeletion.Deleted, await storage.DeleteOrderObjectAsync(Owner, Order, final, default));
        Assert.Equal(ProofObjectDeletion.AlreadyAbsent, await storage.DeleteOrderObjectAsync(Owner, Order, final, default));
        Assert.Equal(ProofObjectDeletion.Deleted, await storage.DeleteOrderObjectAsync(Owner, Order, quarantine, default));
        foreach (var key in new[] { nested, lookalike, otherOwner })
        {
            var refused = await Assert.ThrowsAsync<ProofConflictException>(() =>
                storage.DeleteOrderObjectAsync(Owner, Order, key, default));
            Assert.Equal("NOT_AN_ORDER_OBJECT", refused.Code);
        }

        Assert.Equal(
            new[] { lookalike, nested, otherOwner }.Order(StringComparer.Ordinal),
            gateway.Names.Order(StringComparer.Ordinal));

        // A quarantine listing passes the store's modification time through, or none when it reported none.
        gateway.PutRaw(ProofObjectKeys.Quarantine(Owner, Order, Guid.NewGuid()), null);
        Assert.Contains(await ToListAsync(storage.ListQuarantineAsync(default)), item => item.LastModified is null);
    }

    [Fact]
    public async Task The_disabled_store_never_lists_or_deletes_an_order_object()
    {
        var storage = new DisabledProofObjectStorage();
        Assert.Throws<ProofStorageUnavailableException>(() => storage.ListOrderObjectKeysAsync(Owner, Order, default));
        await Assert.ThrowsAsync<ProofStorageUnavailableException>(() =>
            storage.DeleteOrderObjectAsync(Owner, Order, ProofObjectKeys.Final(Owner, Order, Guid.NewGuid()), default));
    }

    [Theory]
    [InlineData(HttpStatusCode.Accepted, null, true)]
    [InlineData(HttpStatusCode.NotFound, "BlobNotFound", false)]
    public async Task The_blob_gateway_deletes_with_snapshots_and_reads_only_a_missing_blob_as_absent(
        HttpStatusCode status,
        string? errorCode,
        bool expected)
    {
        var transport = new AnsweringTransport(status, errorCode);
        var gateway = Gateway(transport);

        Assert.Equal(expected, await gateway.DeleteAsync(ProofObjectKeys.Final(Owner, Order, Guid.NewGuid()), default));

        var request = Assert.Single(transport.Requests);
        Assert.Equal(HttpMethod.Delete, request.Method);
        Assert.Equal("include", request.DeleteSnapshots);
        Assert.StartsWith($"/proofs/proofs/{Owner:D}/{Order:D}/", request.Path, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "ContainerNotFound")]
    [InlineData(HttpStatusCode.Forbidden, "AuthorizationPermissionMismatch")]
    [InlineData(HttpStatusCode.Conflict, "BlobImmutableDueToPolicy")]
    public async Task The_blob_gateway_never_reads_a_missing_container_or_a_refusal_as_already_deleted(
        HttpStatusCode status,
        string errorCode)
    {
        var gateway = Gateway(new AnsweringTransport(status, errorCode));

        var failure = await Assert.ThrowsAsync<RequestFailedException>(() =>
            gateway.DeleteAsync(ProofObjectKeys.Final(Owner, Order, Guid.NewGuid()), default));
        Assert.Equal((int)status, failure.Status);
    }

    [Fact]
    public async Task The_validation_pass_deletes_quarantine_objects_from_their_seventh_day_and_validates_the_rest()
    {
        var day6 = Quarantined(Now.AddDays(-6));
        var day7 = Quarantined(Now.AddDays(-7));
        var day8 = Quarantined(Now.AddDays(-8));
        var unknown = Quarantined(null);
        using var harness = new PassHarness([day6, day7, day8, unknown], new RetentionSettings(Enabled: true, DryRun: false));

        await harness.Processor.ProcessAvailableAsync(default);

        // Which objects go matters, not in which order: the keys carry random identifiers, so both sides are sorted.
        Assert.Equal(
            new[] { day7.ObjectKey, day8.ObjectKey }.Order(StringComparer.Ordinal),
            harness.Storage.DeletedQuarantine.Order(StringComparer.Ordinal));
        // The objects kept, the one without a modification time included, go on to the POD-001 validation.
        Assert.Equal(
            new[] { day6.ObjectKey, unknown.ObjectKey }.Order(StringComparer.Ordinal),
            harness.Scanner.Seen.Order(StringComparer.Ordinal));
        Assert.Equal(
            [("age_unknown", 1L), ("deleted", 2L), ("due", 2L)],
            harness.Measurements.Totals());
        Assert.Empty(harness.Errors);
    }

    [Fact]
    public async Task A_dry_run_counts_the_due_objects_deletes_nothing_and_validates_everything()
    {
        var day7 = Quarantined(Now.AddDays(-7));
        var day30 = Quarantined(Now.AddDays(-30));
        var day1 = Quarantined(Now.AddDays(-1));
        using var harness = new PassHarness([day7, day30, day1], new RetentionSettings(Enabled: true, DryRun: true));

        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Empty(harness.Storage.DeletedQuarantine);
        Assert.Equal(3, harness.Scanner.Seen.Count);
        Assert.Equal([("due", 2L)], harness.Measurements.Totals());
    }

    [Fact]
    public async Task With_the_scanner_disabled_the_pass_only_deletes_what_is_due()
    {
        var day7 = Quarantined(Now.AddDays(-7));
        var day2 = Quarantined(Now.AddDays(-2));
        using var harness = new PassHarness(
            [day7, day2], new RetentionSettings(Enabled: true, DryRun: false), scannerEnabled: false);

        await harness.Processor.ProcessAvailableAsync(default);

        Assert.Equal([day7.ObjectKey], harness.Storage.DeletedQuarantine);
        Assert.Empty(harness.Scanner.Seen);
        Assert.Equal([("deleted", 1L), ("due", 1L)], harness.Measurements.Totals());
    }

    [Fact]
    public async Task A_failed_deletion_is_counted_logged_without_its_key_and_fails_the_pass_after_the_others_ran()
    {
        var failing = Quarantined(Now.AddDays(-9));
        var deleted = Quarantined(Now.AddDays(-10));
        var kept = Quarantined(Now.AddDays(-3));
        using var harness = new PassHarness([failing, deleted, kept], new RetentionSettings(Enabled: true, DryRun: false));
        harness.Storage.FailDeleting = failing.ObjectKey;

        await Assert.ThrowsAsync<ProofStorageUnavailableException>(() => harness.Processor.ProcessAvailableAsync(default));

        Assert.Equal([deleted.ObjectKey], harness.Storage.DeletedQuarantine);
        // The failed object is not validated this pass; the next pass retries its deletion.
        Assert.Equal([kept.ObjectKey], harness.Scanner.Seen);
        Assert.Equal([("deleted", 1L), ("due", 2L), ("failed", 1L)], harness.Measurements.Totals());
        var error = Assert.Single(harness.Errors);
        Assert.Equal("A quarantine object past its retention could not be deleted.", error);
        Assert.DoesNotContain("quarantine/", error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Without_retention_the_pass_deletes_nothing_and_without_the_scanner_too_it_lists_nothing()
    {
        var old = Quarantined(Now.AddDays(-400));
        using (var harness = new PassHarness([old], new RetentionSettings(Enabled: false, DryRun: false)))
        {
            await harness.Processor.ProcessAvailableAsync(default);
            Assert.Empty(harness.Storage.DeletedQuarantine);
            Assert.Equal([old.ObjectKey], harness.Scanner.Seen);
            Assert.Empty(harness.Measurements.Totals());
        }

        using (var harness = new PassHarness(
                   [old], new RetentionSettings(Enabled: false, DryRun: false), scannerEnabled: false))
        {
            await harness.Processor.ProcessAvailableAsync(default);
            Assert.Equal(0, harness.Storage.Listings);
        }
    }

    [Fact]
    public void Quarantine_telemetry_accepts_only_its_four_outcomes()
    {
        using var telemetry = new PrivacyRetentionQuarantineTelemetry();
        Assert.Equal("privacy.retention.quarantine", PrivacyRetentionQuarantineTelemetry.InstrumentName);
        Assert.Equal("Paquetenvia.Privacy.Retention", telemetry.Meter.Name);
        foreach (var outcome in new[] { "due", "deleted", "age_unknown", "failed" })
        {
            telemetry.Record(outcome);
        }

        foreach (var outcome in new[] { "erased", "DUE", string.Empty, "skipped" })
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => telemetry.Record(outcome));
        }
    }

    [Fact]
    public void The_photo_step_sql_uses_the_photo_clock_and_the_holds_locks_the_order_for_share_and_only_inserts_records()
    {
        Assert.Equal(
            $"""
            (CASE
              WHEN o.status='CLAIM_RESOLVED' AND o.claim_window_ends_at IS NOT NULL THEN o.claim_window_ends_at
              WHEN {PrivacyRetentionClockSql.OrderEnded} THEN GREATEST(o.updated_at,o.finalized_at)
              ELSE {PrivacyRetentionClockSql.OrderContactClock}
            END)
            """,
            PrivacyRetentionClockSql.OrderPhotoClock);
        Assert.Equal("custody_proof_objects", ProofObjectRetentionStep.StepName);
        foreach (var sql in new[] { ProofObjectRetentionStep.CountSql, ProofObjectRetentionStep.SelectOrdersSql, ProofObjectRetentionStep.RecheckOrderSql })
        {
            Assert.Contains(PrivacyRetentionClockSql.OrderPhotoClock, sql, StringComparison.Ordinal);
            Assert.Contains($"NOT {PrivacyRetentionClockSql.OrderHeld}", sql, StringComparison.Ordinal);
            Assert.Contains("o.owner_org_id=@org", sql, StringComparison.Ordinal);
        }

        Assert.Contains("ORDER BY o.id", ProofObjectRetentionStep.SelectOrdersSql, StringComparison.Ordinal);
        Assert.Contains("o.id > @after", ProofObjectRetentionStep.SelectOrdersSql, StringComparison.Ordinal);
        Assert.EndsWith("FOR SHARE OF o;", ProofObjectRetentionStep.LockOrderSql, StringComparison.Ordinal);
        Assert.Contains("pg_advisory_xact_lock", ProofObjectRetentionStep.AdvisoryLockSql, StringComparison.Ordinal);
        Assert.Contains(
            "NOT EXISTS (SELECT 1 FROM custody.proof_object_erasures e WHERE e.proof_id=p.id)",
            ProofObjectRetentionStep.UnrecordedProof,
            StringComparison.Ordinal);
        var insert = ProofObjectRetentionStep.InsertRecordsSql;
        Assert.StartsWith("INSERT INTO custody.proof_object_erasures (proof_id,order_id,owner_org_id,operator_org_id,rule,erased_at)", insert, StringComparison.Ordinal);
        Assert.Contains("ON CONFLICT (proof_id) DO NOTHING", insert, StringComparison.Ordinal);
        Assert.Contains("p.order_id=@order AND p.owner_org_id=@org", insert, StringComparison.Ordinal);
        foreach (var sql in new[]
                 {
                     ProofObjectRetentionStep.CountSql, ProofObjectRetentionStep.SelectOrdersSql,
                     ProofObjectRetentionStep.LockOrderSql, ProofObjectRetentionStep.RecheckOrderSql,
                     ProofObjectRetentionStep.SelectProofsSql, insert,
                 })
        {
            // The clock is the cycle's, never the database's; nothing is updated or deleted, and no photo is read.
            Assert.DoesNotContain("now()", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("clock_timestamp", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("interval", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("UPDATE ", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("recipient_name_ciphertext", sql, StringComparison.Ordinal);
            Assert.DoesNotContain("FOR UPDATE", sql, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_photo_step_is_composed_only_on_the_worker_custody_composition_with_its_validation_pass()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:PaqueteriaWorker"] = "Host=127.0.0.1;Port=1;Database=ops006;Username=unused;Password=unused",
            })
            .Build();

        var bare = new ServiceCollection();
        Assert.Throws<InvalidOperationException>(() => bare.AddCustodyPrivacyRetention(configuration));

        var withoutPass = new ServiceCollection();
        withoutPass.AddCustodyInfrastructure(configuration, new TestingEnvironment(), addValidationWorker: false);
        var refused = Assert.Throws<InvalidOperationException>(() => withoutPass.AddCustodyPrivacyRetention(configuration));
        Assert.Contains("addValidationWorker: true", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(withoutPass, descriptor => descriptor.ServiceType == typeof(IPrivacyRetentionStep));

        var worker = new ServiceCollection();
        worker.AddCustodyInfrastructure(configuration, new TestingEnvironment(), addValidationWorker: true);
        worker.AddCustodyPrivacyRetention(configuration);
        worker.AddCustodyPrivacyRetention(configuration);
        var step = Assert.Single(worker, descriptor => descriptor.ServiceType == typeof(IPrivacyRetentionStep));
        Assert.Equal(typeof(ProofObjectRetentionStep), step.ImplementationType);
        Assert.Equal(ServiceLifetime.Singleton, step.Lifetime);
        Assert.Single(worker, descriptor => descriptor.ServiceType == typeof(PrivacyRetentionQuarantineTelemetry));
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>A quarantine object with valid signed metadata, so a kept one reaches the scanner.</summary>
    private static ProofObjectDescriptor Quarantined(DateTimeOffset? lastModified)
    {
        var order = Guid.NewGuid();
        var session = Guid.NewGuid();
        return new(
            ProofObjectKeys.Quarantine(Owner, order, session),
            68,
            "image/png",
            "\"etag-ops006\"",
            null,
            new Dictionary<string, string>
            {
                [S3CompatibleProofObjectStorage.SessionIdMetadata] = session.ToString("D"),
                [S3CompatibleProofObjectStorage.OrderIdMetadata] = order.ToString("D"),
                [S3CompatibleProofObjectStorage.OwnerOrganizationIdMetadata] = Owner.ToString("D"),
                [S3CompatibleProofObjectStorage.RequestedByMetadata] = Guid.NewGuid().ToString("D"),
                [S3CompatibleProofObjectStorage.ProofTypeMetadata] = ProofType.DeliveryPhoto.ToContractValue(),
                [S3CompatibleProofObjectStorage.SizeBytesMetadata] = "68",
            },
            lastModified);
    }

    private static AzureBlobProofGateway Gateway(AnsweringTransport transport) =>
        new(
            Options.Create(new ProofStorageOptions
            {
                AzureBlob = new AzureBlobProofStorageOptions
                {
                    ServiceUri = "https://stops006synthetic.blob.core.windows.net",
                    ContainerName = "proofs",
                },
            }),
            new SyntheticCredential(),
            transport.Transport);

    private static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source)
    {
        var list = new List<T>();
        await foreach (var item in source)
        {
            list.Add(item);
        }

        return list;
    }

    private sealed record RetentionSettings(bool Enabled, bool DryRun);

    /// <summary>One validation pass over a fixed listing, with a scanner whose verdict is always pending (no database).</summary>
    private sealed class PassHarness : IDisposable
    {
        private readonly CustodyDbContext _dbContext;
        private readonly ServiceProvider _scopes;
        private readonly ProofTelemetry _telemetry;
        private readonly PrivacyRetentionQuarantineTelemetry _quarantineTelemetry = new();

        public PassHarness(IReadOnlyList<ProofObjectDescriptor> objects, RetentionSettings retention, bool scannerEnabled = true)
        {
            Storage = new QuarantineStore(objects);
            Scanner = new PendingScanner(scannerEnabled);
            Measurements = new QuarantineMeasurements(_quarantineTelemetry);
            var options = Options.Create(new ProofStorageOptions { MaximumConcurrency = 2 });
            _telemetry = new ProofTelemetry(options);
            var state = new TenantDatabaseExecutionState();
            // Never opened: the pending verdict returns before any claim.
            _dbContext = new CustodyDbContext(
                new DbContextOptionsBuilder<CustodyDbContext>()
                    .UseNpgsql("Host=127.0.0.1;Port=1;Database=ops006;Username=unused;Password=unused")
                    .Options,
                state);
            var dbContext = _dbContext;
            _scopes = new ServiceCollection()
                .AddScoped(_ => new WorkerTenantTransactionContext<CustodyDbContext>(dbContext, state))
                .AddScoped<IAppendOnlyAuditWriter, UnusedAuditWriter>()
                .BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            Processor = new ProofValidationProcessor(
                _scopes.GetRequiredService<IServiceScopeFactory>(),
                Storage,
                Scanner,
                new AuditPayloadRedactor(),
                options,
                new FixedClock(Now),
                _telemetry,
                Operations.SyntheticPseudonymizer.Create(),
                new ErrorCollector(Errors),
                Options.Create(new PrivacyRetentionOptions { Enabled = retention.Enabled, DryRun = retention.DryRun }),
                _quarantineTelemetry);
        }

        public ProofValidationProcessor Processor { get; }

        public QuarantineStore Storage { get; }

        public PendingScanner Scanner { get; }

        public QuarantineMeasurements Measurements { get; }

        public ConcurrentQueue<string> Errors { get; } = new();

        public void Dispose()
        {
            Measurements.Dispose();
            _quarantineTelemetry.Dispose();
            _telemetry.Dispose();
            _scopes.Dispose();
            _dbContext.Dispose();
        }
    }

    private sealed class QuarantineStore(IReadOnlyList<ProofObjectDescriptor> objects) : IProofObjectStorage
    {
        private int _listings;

        public ConcurrentQueue<string> DeletedQuarantine { get; } = new();

        public string? FailDeleting { get; set; }

        public int Listings => Volatile.Read(ref _listings);

        public bool IsEnabled => true;

        public async IAsyncEnumerable<ProofObjectDescriptor> ListQuarantineAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _listings);
            foreach (var item in objects)
            {
                await Task.Yield();
                yield return item;
            }
        }

        public Task DeleteQuarantineAsync(string objectKey, string? versionId, CancellationToken cancellationToken)
        {
            if (objectKey == FailDeleting)
            {
                return Task.FromException(new ProofStorageUnavailableException());
            }

            DeletedQuarantine.Enqueue(objectKey);
            return Task.CompletedTask;
        }

        public Task<bool> CheckHealthAsync(CancellationToken cancellationToken) => throw Unexpected();

        public Task<ProofUploadGrant> CreateUploadGrantAsync(
            Guid ownerOrganizationId, Guid orderId, Guid sessionId, Guid requestedBy, ProofType proofType,
            string contentType, long sizeBytes, byte[]? sha256, DateTimeOffset expiresAt,
            CancellationToken cancellationToken) => throw Unexpected();

        public Task<Stream> OpenReadAsync(string objectKey, string? versionId, CancellationToken cancellationToken) =>
            throw Unexpected();

        public Task PromoteAsync(ValidatedProofObject proof, CancellationToken cancellationToken) => throw Unexpected();

        public Task<ProofObjectDescriptor?> HeadAsync(string objectKey, CancellationToken cancellationToken) =>
            throw Unexpected();

        public Task<string> CreateInternalDownloadUrlAsync(string objectKey, CancellationToken cancellationToken) =>
            throw Unexpected();

        public IAsyncEnumerable<string> ListOrderObjectKeysAsync(
            Guid ownerOrganizationId, Guid orderId, CancellationToken cancellationToken) => throw Unexpected();

        public Task<ProofObjectDeletion> DeleteOrderObjectAsync(
            Guid ownerOrganizationId, Guid orderId, string objectKey, CancellationToken cancellationToken) =>
            throw Unexpected();

        private static InvalidOperationException Unexpected() => new("Unexpected proof storage call.");
    }

    /// <summary>Records each object that reached validation; its verdict is always pending, so nothing is claimed.</summary>
    private sealed class PendingScanner(bool enabled) : IProofThreatScanner
    {
        public ConcurrentQueue<string> Seen { get; } = new();

        public bool IsEnabled => enabled;

        public ValueTask<ProofThreatScanResult> ScanAsync(Stream content, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("Unexpected scan.");

        public ValueTask<bool> IsVerdictPendingAsync(ProofObjectDescriptor descriptor, CancellationToken cancellationToken)
        {
            Seen.Enqueue(descriptor.ObjectKey);
            return ValueTask.FromResult(true);
        }
    }

    /// <summary>Listens to one quarantine telemetry instance only, so tests running in parallel cannot add to it.</summary>
    private sealed class QuarantineMeasurements : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly ConcurrentQueue<(string Outcome, long Value)> _values = new();

        public QuarantineMeasurements(PrivacyRetentionQuarantineTelemetry telemetry)
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, telemetry.Meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
            {
                Assert.Equal(PrivacyRetentionQuarantineTelemetry.InstrumentName, instrument.Name);
                var tag = Assert.Single(tags.ToArray());
                Assert.Equal("outcome", tag.Key);
                _values.Enqueue(((string)tag.Value!, value));
            });
            _listener.Start();
        }

        public (string Outcome, long Value)[] Totals() =>
            _values.GroupBy(item => item.Outcome)
                .Select(group => (group.Key, group.Sum(item => item.Value)))
                .OrderBy(item => item.Key, StringComparer.Ordinal)
                .ToArray();

        public void Dispose() => _listener.Dispose();
    }

    private sealed class ErrorCollector(ConcurrentQueue<string> errors) : ILogger<ProofValidationProcessor>
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error)
            {
                errors.Enqueue(formatter(state, exception));
            }
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class UnusedAuditWriter : IAppendOnlyAuditWriter
    {
        public Task WriteAsync(DbConnection connection, DbTransaction transaction, AuditEntry entry, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("No audit row is expected.");
    }

    private sealed class TestingEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = nameof(ProofObjectRetentionTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class SyntheticCredential : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            new("synthetic-token", DateTimeOffset.UtcNow.AddHours(1));

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext requestContext,
            CancellationToken cancellationToken) => ValueTask.FromResult(GetToken(requestContext, cancellationToken));
    }

    /// <summary>A Blob endpoint that answers every request with one status and error code, and records each request.</summary>
    private sealed class AnsweringTransport(HttpStatusCode status, string? errorCode) : HttpMessageHandler
    {
        private readonly ConcurrentQueue<(HttpMethod Method, string Path, string? DeleteSnapshots)> _requests = new();
        private HttpPipelineTransport? _transport;

        internal HttpPipelineTransport Transport => _transport ??= new HttpClientTransport(new HttpClient(this));

        internal IReadOnlyCollection<(HttpMethod Method, string Path, string? DeleteSnapshots)> Requests => _requests.ToArray();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            _requests.Enqueue((
                request.Method,
                Uri.UnescapeDataString(request.RequestUri!.AbsolutePath),
                request.Headers.TryGetValues("x-ms-delete-snapshots", out var values) ? values.Single() : null));
            // As the service answers: the error code in its header and in the XML body.
            var response = new HttpResponseMessage(status)
            {
                Content = errorCode is null
                    ? new StringContent(string.Empty)
                    : new StringContent(
                        $"<?xml version=\"1.0\" encoding=\"utf-8\"?><Error><Code>{errorCode}</Code><Message>synthetic</Message></Error>",
                        System.Text.Encoding.UTF8,
                        "application/xml"),
            };
            if (errorCode is not null)
            {
                response.Headers.Add("x-ms-error-code", errorCode);
            }

            response.Headers.Add("x-ms-request-id", Guid.NewGuid().ToString("D"));
            return Task.FromResult(response);
        }
    }
}

/// <summary>RETENTION-DELETIONS-2026-12-26: a blob put straight into the fake container, with or without a modification time.</summary>
public sealed partial class InMemoryProofBlobGateway
{
    public void PutRaw(string name, DateTimeOffset? lastModified)
    {
        var etag = $"\"0x{Interlocked.Increment(ref _etag):X}\"";
        _blobs[name] = (
            new ProofBlob(name, 1, "image/png", etag, lastModified, new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)),
            [0x89]);
    }
}
