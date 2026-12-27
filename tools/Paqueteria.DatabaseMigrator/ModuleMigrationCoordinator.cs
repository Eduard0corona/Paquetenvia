using Identity.Infrastructure.Persistence;
using Identity.Infrastructure.Persistence.Migrations;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Locations.Infrastructure.Persistence;
using Locations.Infrastructure.Persistence.Migrations;
using Organizations.Infrastructure.Persistence;
using Organizations.Infrastructure.Persistence.Migrations;
using Paqueteria.Infrastructure.Database.Baseline;
using Paqueteria.Infrastructure.Tenancy;
using Pricing.Infrastructure.Persistence;
using Pricing.Infrastructure.Persistence.Migrations;
using Orders.Infrastructure.Persistence;
using Orders.Infrastructure.Persistence.Migrations;
using Drivers.Infrastructure.Persistence;
using Drivers.Infrastructure.Persistence.Migrations;
using Finance.Infrastructure.Persistence;
using Finance.Infrastructure.Persistence.Migrations;
using Dispatch.Infrastructure.Persistence;
using Dispatch.Infrastructure.Persistence.Migrations;
using Custody.Infrastructure.Persistence;
using Custody.Infrastructure.Persistence.Migrations;
using Incidents.Infrastructure.Persistence;
using Incidents.Infrastructure.Persistence.Migrations;
using Notifications.Infrastructure.Persistence;
using Notifications.Infrastructure.Persistence.Migrations;
using Paqueteria.Infrastructure.DataProtection;
using Paqueteria.Infrastructure.DataProtection.Migrations;
using Paqueteria.Infrastructure.Database.Evolution;
using Paqueteria.Infrastructure.Database.Evolution.Migrations;

internal sealed record ModuleMigrationState(
    string Module,
    string HistoryTable,
    string MigrationId,
    string Status);

internal sealed class ModuleMigrationCoordinator
{
    private static readonly (string Module, string HistoryTable, string MigrationId, string SourcePath)[] Contracts =
    [
        ("Identity", "__ef_migrations_history_identity", AddBffSessionStore.MigrationId,
            "src/Modules/Identity/Identity.Infrastructure/Persistence/Migrations/20260927000400_AddBffSessionStore.cs"),
        ("Organizations", "__ef_migrations_history_organizations", AddPrivacyRetentionDiscovery.MigrationId,
            "src/Modules/Organizations/Organizations.Infrastructure/Persistence/Migrations/20261226000100_AddPrivacyRetentionDiscovery.cs"),
        ("Locations", "__ef_migrations_history_locations", AddLocationPiiErasure.MigrationId,
            "src/Modules/Locations/Locations.Infrastructure/Persistence/Migrations/20261226000200_AddLocationPiiErasure.cs"),
        ("Drivers", "__ef_migrations_history_drivers", AddInPersonDriverDocuments.MigrationId,
            "src/Modules/Drivers/Drivers.Infrastructure/Persistence/Migrations/20261102000100_AddInPersonDriverDocuments.cs"),
        ("Pricing", "__ef_migrations_history_pricing", ResolveDriverIdentitySubjectInMasterDataLoader.MigrationId,
            "src/Modules/Pricing/Pricing.Infrastructure/Persistence/Migrations/20261106000100_ResolveDriverIdentitySubjectInMasterDataLoader.cs"),
        ("Orders", "__ef_migrations_history_orders", AddOrderTransitionReasons.MigrationId,
            "src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20261226000500_AddOrderTransitionReasons.cs"),
        ("Dispatch", "__ef_migrations_history_dispatch", AddAssignmentReadIndexes.MigrationId,
            "src/Modules/Dispatch/Dispatch.Infrastructure/Persistence/Migrations/20261020000100_AddAssignmentReadIndexes.cs"),
        ("Custody", "__ef_migrations_history_custody", AddProofObjectErasures.MigrationId,
            "src/Modules/Custody/Custody.Infrastructure/Persistence/Migrations/20261226000300_AddProofObjectErasures.cs"),
        ("Incidents", "__ef_migrations_history_incidents", AddIncidentResolutionReason.MigrationId,
            "src/Modules/Incidents/Incidents.Infrastructure/Persistence/Migrations/20261226000400_AddIncidentResolutionReason.cs"),
        ("Finance", "__ef_migrations_history_finance", EnforceSettlementLedgerIntegrity.MigrationId,
            "src/Modules/Finance/Finance.Infrastructure/Persistence/Migrations/20260925000100_EnforceSettlementLedgerIntegrity.cs"),
        ("Notifications", "__ef_migrations_history_notifications", AddRecipientNoticeReceipts.MigrationId,
            "src/Modules/Notifications/Notifications.Infrastructure/Persistence/Migrations/20261029000100_AddRecipientNoticeReceipts.cs"),
        ("DataProtection", PlatformDataProtectionSchema.MigrationsHistoryTable,
            AddDistributedDataProtectionKeyRing.MigrationId,
            "src/BuildingBlocks/Paqueteria.Infrastructure/DataProtection/Migrations/20260922000100_AddDistributedDataProtectionKeyRing.cs"),
        // Runs last: it re-establishes the AI-06 bootstrap functions after every module lane.
        ("PlatformEvolution", PlatformEvolutionSchema.MigrationsHistoryTable,
            BoundTrackingLinksToOrderLifecycle.MigrationId,
            "src/BuildingBlocks/Paqueteria.Infrastructure/Database/Evolution/Migrations/20260929000200_BoundTrackingLinksToOrderLifecycle.cs"),
    ];

    public static IReadOnlyList<ModuleMigrationState> VerifySources()
    {
        var root = RepositoryRootLocator.Find();
        var result = new List<ModuleMigrationState>();
        foreach (var contract in Contracts)
        {
            var path = Path.Combine(root, contract.SourcePath.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(path))
            {
                throw new BaselineVerificationException($"{contract.Module} adoption migration is missing.");
            }

            var source = File.ReadAllText(path);
            var validEvolution = contract.Module switch
            {
                // BFF-SESSION-TABLE-SHAPE: the lane only adds the session table, its executor and five
                // functions; dropping them would break a fresh AI-06/AI-18 baseline, so rollback fails closed.
                "Identity" =>
                    source.Contains("BFF_SESSION_SCHEMA_DOWNGRADE_NOT_SUPPORTED", StringComparison.Ordinal) &&
                    !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
                    !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
                    !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
                    !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
                    !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
                    !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
                    !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
                    !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal),
                // MDM-001-DRIVER-SUB-2026-11-06: the lane's latest migration replaces the loader function with one
                // derived from the America/Mazatlan one by reviewed edits (a driver is named by user_id or by the
                // AuthCenter sub) and grants the executor exactly SELECT (identity_subject) on identity.users; its
                // rollback revokes that grant and restores the previous function. No table, role or row is added,
                // dropped, deleted or rewritten. The America/Mazatlan step is verified below with its own rule.
                "Pricing" => IsDriverSubjectLoaderSource(source),
                // NTF-RECIPIENT-NOTICE-RECEIPTS-2026-10-25 (AI-08 NTF-006): the lane's latest step creates the receipt
                // executor (idempotently, never dropped), the automatic-reply store and the five executor functions with
                // their exact column grants; its rollback refuses while any automatic-reply request exists and otherwise
                // drops only those and revokes the executor's privileges. NTF-RECIPIENT-NOTICE-CAPS-2026-10-23,
                // NTF-RECIPIENT-NOTICES-2026-10-20, OBS-003-OUTBOX-TRACE-CONTEXT, RTM-API-REALTIME-DISPATCHER-ROLE and the
                // earlier steps are verified below with their own rules.
                "Notifications" => IsRecipientNoticeReceiptsSource(source),
                // SET-001: the settlement ledger is append-only, so the lane only ever adds guards to
                // the canonical tables and its rollback fails closed.
                "Finance" =>
                    source.Contains("SET-001 rollback blocked", StringComparison.Ordinal) &&
                    !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
                    !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
                    !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
                    !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
                    !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal),
                // ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (AI-08 OPS-006 part G): the lane's latest step only
                // creates the table of protected transition reasons with its index, FORCE RLS policy, consistency
                // trigger and function, update guard and exact runtime privileges; its rollback refuses while any row
                // exists and otherwise drops only that table and function. NTF-RECIPIENT-NOTICES-2026-10-20,
                // DP-INDEXES-ORDERS-DISPATCH and ORD-AUTO-CLOSE are verified below with their own rules;
                // ORD-SERVICE-WINDOW-OPTIONAL, TRK-002-AUTO-LINK and LIF-001 with their fail-closed rollbacks.
                "Orders" => IsOrderTransitionReasonsSource(source),
                // RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part D): the lane's latest step only creates the
                // append-only record of deleted proof objects with its FORCE RLS policy, its two triggers, its trigger
                // function and exact runtime privileges; its rollback refuses while any record exists and otherwise
                // drops only that table and function. OPS-003-CLEANUP-ROLE and its BFF session purge are verified below
                // with their own rules.
                "Custody" => IsProofObjectErasuresSource(source),
                // RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006): the lane's latest step only adds the retention
                // executor, its one column grant and its read-only organization discovery function; its rollback drops
                // exactly that function. POLICY-VERSIONS-PER-ORG-2026-10-02, REG-001 and REG-002 are verified below with
                // their own rules.
                "Organizations" => IsPrivacyRetentionDiscoverySource(source),
                // OBS-003-OUTBOX-TRACE-CONTEXT-2026-10-13: the lane's latest migration only adds the nullable
                // trace_parent column and its check to both outbox tables, one executor column grant and the operator
                // outbox definer body derived from the published one; its rollback, refused while the Notifications
                // step that writes the column is recorded, restores the definer and drops exactly those two columns.
                // DSP-OPERATOR-OWNER-OUTBOX is verified below with its own rule. DP-INDEXES-ORDERS-DISPATCH-2026-10-20
                // follows it: the lane's latest step only adds two read indexes (or adopts the AI-06 ones) and its
                // rollback drops exactly those two; the OBS-003 step is verified below with its own rule.
                "Dispatch" => IsAssignmentReadIndexesSource(source),
                // DRV-DOC-001-IN-PERSON-2026-11-02: the lane's latest step only adds the evidence kind and the review
                // columns of drivers.driver_documents with their five checks (or adopts the AI-06 ones) and makes
                // object_key and sha256 nullable; its rollback refuses while any in-person record, review, reason or
                // revocation exists and otherwise drops exactly those. VOICE-001-MASKED-CALLS-2026-10-11 is verified
                // below with its own rule and DRV-003 as an adoption.
                "Drivers" => IsInPersonDriverDocumentsSource(source),
                // RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part C): the lane's latest step only makes the address
                // and its key version nullable and adds pii_erased_at, locations_pii_erased_check and the index of the
                // rows not erased (or adopts the AI-06 ones); its rollback refuses while any location is erased and
                // otherwise drops exactly those. NTF-RECIPIENT-NOTICES-2026-10-20 is verified below with its own rule and
                // the GEO-001 adoption before it as an adoption.
                "Locations" => IsLocationPiiErasureSource(source),
                // INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26: the lane's latest step only adds the two nullable
                // resolution reason columns of incidents.incidents and their check; its rollback refuses while any
                // incident holds a reason and otherwise drops exactly those. INC-FAILED-ATTEMPT-DISPATCH-DECIDES-2026-10-11
                // and the evidence index before it are verified below with their own rules.
                "Incidents" => IsIncidentResolutionReasonSource(source),
                // SCL-001: dropping the shared key ring invalidates every payload protected by any
                // replica, so the lane is additive and its rollback fails closed.
                "DataProtection" =>
                    source.Contains("SCL001_SCHEMA_DOWNGRADE_NOT_SUPPORTED", StringComparison.Ordinal) &&
                    !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase),
                // TRK-002-AUTO-LINK: only the tracking projection body, with the lifecycle bound; without it
                // derived links would never end, so its rollback fails closed. The pilot deltas before it are
                // verified below with their own rule.
                "PlatformEvolution" =>
                    source.Contains("TRK002_LIFECYCLE_DOWNGRADE_NOT_SUPPORTED", StringComparison.Ordinal) &&
                    IsPlatformEvolutionSource(source),
                _ =>
                    !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
                    !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
                    !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal),
            };
            if (!source.Contains(contract.MigrationId, StringComparison.Ordinal) || !validEvolution)
            {
                throw new BaselineVerificationException(
                    $"{contract.Module} adoption migration is destructive or has an unexpected identifier.");
            }

            result.Add(new ModuleMigrationState(
                contract.Module,
                $"platform.{contract.HistoryTable}",
                contract.MigrationId,
                "VERIFIED"));
        }

        VerifyOrdersSource(
            root,
            AddRecipientNoticeConsents.MigrationId,
            "src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20261023000200_AddRecipientNoticeConsents.cs",
            IsRecipientNoticeConsentsSource);
        VerifyOrdersSource(
            root,
            AddOrderReadIndexes.MigrationId,
            "src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20261020000100_AddOrderReadIndexes.cs",
            IsOrderReadIndexesSource);
        VerifyOrdersSource(
            root,
            AddOrderAutoCloseDiscovery.MigrationId,
            "src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20261010000100_AddOrderAutoCloseDiscovery.cs",
            IsOrderAutoCloseSource);
        VerifyOrdersSource(
            root,
            AddOrderServiceWindow.MigrationId,
            "src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20261002000100_AddOrderServiceWindow.cs",
            IsOrderServiceWindowSource);
        VerifyFailClosedSource(
            root,
            "Orders",
            AddTrackingLinkGenerations.MigrationId,
            "src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20260929000100_AddTrackingLinkGenerations.cs",
            "TRK002_GENERATION_DOWNGRADE_NOT_SUPPORTED");
        VerifyFailClosedSource(
            root,
            "Orders",
            AddOrderLifecycleFinalizationExecutor.MigrationId,
            "src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20260925020000_AddOrderLifecycleFinalizationExecutor.cs",
            "LIF001_SCHEMA_DOWNGRADE_NOT_SUPPORTED");
        VerifyPlatformEvolutionSource(
            root,
            ApplyPilotContractDeltas.MigrationId,
            "src/BuildingBlocks/Paqueteria.Infrastructure/Database/Evolution/Migrations/20260927000100_ApplyPilotContractDeltas.cs");
        VerifyLaneSource(
            root,
            "Locations",
            AddRecipientNoticeContact.MigrationId,
            "src/Modules/Locations/Locations.Infrastructure/Persistence/Migrations/20261020000100_AddRecipientNoticeContact.cs",
            IsRecipientNoticeContactSource);
        VerifyAdoptionSource(
            root,
            "Locations",
            AdoptCanonicalLocationsBaseline.MigrationId,
            "src/Modules/Locations/Locations.Infrastructure/Persistence/Migrations/20260722_AdoptCanonicalLocationsBaseline.cs");
        VerifyAdoptionSource(
            root,
            "Identity",
            AdoptCanonicalIdentityBaseline.MigrationId,
            "src/Modules/Identity/Identity.Infrastructure/Persistence/Migrations/20260722_AdoptCanonicalIdentityBaseline.cs");
        // OPS-003-CLEANUP-ROLE: the BFF session purge only adds its function and grants; every purged row is a
        // lifecycle fact, so its rollback fails closed.
        VerifyLaneSource(
            root,
            "Custody",
            AddBffSessionPurge.MigrationId,
            "src/Modules/Custody/Custody.Infrastructure/Persistence/Migrations/20260927000400_AddBffSessionPurge.cs",
            IsBffSessionPurgeSource);
        VerifyFailClosedSource(
            root,
            "Custody",
            AddOperationalCleanupExecutor.MigrationId,
            "src/Modules/Custody/Custody.Infrastructure/Persistence/Migrations/20260927000100_AddOperationalCleanupExecutor.cs",
            "OPS003_SCHEMA_DOWNGRADE_NOT_SUPPORTED");
        VerifyOrganizationsSource(
            root,
            VersionDispatchPoliciesPerOrganization.MigrationId,
            "src/Modules/Organizations/Organizations.Infrastructure/Persistence/Migrations/20261002000100_VersionDispatchPoliciesPerOrganization.cs",
            IsOrganizationPolicyVersionsSource);
        VerifyOrganizationsSource(
            root,
            AddPendingMemberships.MigrationId,
            "src/Modules/Organizations/Organizations.Infrastructure/Persistence/Migrations/20260927000500_AddPendingMemberships.cs",
            IsPendingMembershipsSource);
        VerifyFailClosedSource(
            root,
            "Organizations",
            AddSelfServiceRegistration.MigrationId,
            "src/Modules/Organizations/Organizations.Infrastructure/Persistence/Migrations/20260927000400_AddSelfServiceRegistration.cs",
            "REG001_DOWNGRADE_BLOCKED_PENDING_ORGANIZATIONS");
        VerifyAdoptionSource(
            root,
            "Organizations",
            AdoptCanonicalOrganizationsBaseline.MigrationId,
            "src/Modules/Organizations/Organizations.Infrastructure/Persistence/Migrations/20260722_AdoptCanonicalOrganizationsBaseline.cs");
        VerifyAdoptionSource(
            root,
            "Pricing",
            AdoptCanonicalPricingBaseline.MigrationId,
            "src/Modules/Pricing/Pricing.Infrastructure/Persistence/Migrations/20260722_AdoptCanonicalPricingBaseline.cs");
        VerifyPricingSource(
            root,
            AddMasterDataLoader.MigrationId,
            "src/Modules/Pricing/Pricing.Infrastructure/Persistence/Migrations/20260928000100_AddMasterDataLoader.cs",
            IsMasterDataLoaderSource);
        VerifyPricingSource(
            root,
            VersionPricingPolicyPerOrganization.MigrationId,
            "src/Modules/Pricing/Pricing.Infrastructure/Persistence/Migrations/20260928000200_VersionPricingPolicyPerOrganization.cs",
            IsPolicyVersionColumnSource);
        VerifyPricingSource(
            root,
            StoreTariffPolicyVersionInMasterDataLoader.MigrationId,
            "src/Modules/Pricing/Pricing.Infrastructure/Persistence/Migrations/20260928000300_StoreTariffPolicyVersionInMasterDataLoader.cs",
            IsPricingLoaderPolicyVersionSource);
        VerifyPricingSource(
            root,
            HardenMasterDataLoaderOperatorBoundary.MigrationId,
            "src/Modules/Pricing/Pricing.Infrastructure/Persistence/Migrations/20260928000400_HardenMasterDataLoaderOperatorBoundary.cs",
            IsMasterDataLoaderHardeningSource);
        VerifyPricingSource(
            root,
            RequireVatIncludedTariffsInMasterDataLoader.MigrationId,
            "src/Modules/Pricing/Pricing.Infrastructure/Persistence/Migrations/20260929000200_RequireVatIncludedTariffsInMasterDataLoader.cs",
            IsVatIncludedLoaderSource);
        VerifyPricingSource(
            root,
            RequireMazatlanTimeZoneInMasterDataLoader.MigrationId,
            "src/Modules/Pricing/Pricing.Infrastructure/Persistence/Migrations/20261002000100_RequireMazatlanTimeZoneInMasterDataLoader.cs",
            IsMazatlanTimeZoneLoaderSource);
        VerifyAdoptionSource(
            root,
            "Dispatch",
            AdoptCanonicalDispatchAssignmentsBaseline.MigrationId,
            "src/Modules/Dispatch/Dispatch.Infrastructure/Persistence/Migrations/20260723_AdoptCanonicalDispatchAssignmentsBaseline.cs");
        VerifyLaneSource(
            root,
            "Drivers",
            AddDriverVoiceBridge.MigrationId,
            "src/Modules/Drivers/Drivers.Infrastructure/Persistence/Migrations/20261011000100_AddDriverVoiceBridge.cs",
            IsDriverVoiceBridgeSource);
        VerifyAdoptionSource(
            root,
            "Drivers",
            AdoptCanonicalDriversBaseline.MigrationId,
            "src/Modules/Drivers/Drivers.Infrastructure/Persistence/Migrations/20260723_AdoptCanonicalDriversBaseline.cs");
        VerifyAdoptionSource(
            root,
            "Drivers",
            AdoptCanonicalDriverPositions.MigrationId,
            "src/Modules/Drivers/Drivers.Infrastructure/Persistence/Migrations/20260725000156_AdoptCanonicalDriverPositions.cs");
        VerifyAdoptionSource(
            root,
            "Orders",
            AdoptCanonicalOrdersBaseline.MigrationId,
            "src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20260722_AdoptCanonicalOrdersBaseline.cs");
        VerifyAdoptionSource(
            root,
            "Custody",
            AdoptCanonicalCustodyProofsBaseline.MigrationId,
            "src/Modules/Custody/Custody.Infrastructure/Persistence/Migrations/20260725_AdoptCanonicalCustodyProofsBaseline.cs");
        VerifyAdoptionSource(
            root,
            "Orders",
            AddRealtimeResynchronizationCursor.MigrationId,
            "src/Modules/Orders/Orders.Infrastructure/Persistence/Migrations/20260725010000_AddRealtimeResynchronizationCursor.cs");
        VerifyAdoptionSource(
            root,
            "Incidents",
            AdoptCanonicalIncidentsBaseline.MigrationId,
            "src/Modules/Incidents/Incidents.Infrastructure/Persistence/Migrations/20260922_AdoptCanonicalIncidentsBaseline.cs");
        VerifyNotificationsSource(
            root,
            FailStaleWhatsAppNotificationLeases.MigrationId,
            "src/Modules/Notifications/Notifications.Infrastructure/Persistence/Migrations/20261003000100_FailStaleWhatsAppNotificationLeases.cs");
        VerifyLaneSource(
            root,
            "Notifications",
            AddRecipientNoticeLane.MigrationId,
            "src/Modules/Notifications/Notifications.Infrastructure/Persistence/Migrations/20261020000100_AddRecipientNoticeLane.cs",
            IsRecipientNoticeLaneSource);
        VerifyLaneSource(
            root,
            "Notifications",
            AddRecipientNoticeCounts.MigrationId,
            "src/Modules/Notifications/Notifications.Infrastructure/Persistence/Migrations/20261023000100_AddRecipientNoticeCounts.cs",
            IsRecipientNoticeCountsSource);
        VerifyLaneSource(
            root,
            "Notifications",
            CarryOutboxTraceContext.MigrationId,
            "src/Modules/Notifications/Notifications.Infrastructure/Persistence/Migrations/20261013000200_CarryOutboxTraceContext.cs",
            IsNotificationsTraceContextSource);
        VerifyLaneSource(
            root,
            "Notifications",
            AddRealtimeDispatcherRole.MigrationId,
            "src/Modules/Notifications/Notifications.Infrastructure/Persistence/Migrations/20261012000100_AddRealtimeDispatcherRole.cs",
            IsRealtimeDispatcherRoleSource);
        VerifyLaneSource(
            root,
            "Dispatch",
            AddOutboxTraceContext.MigrationId,
            "src/Modules/Dispatch/Dispatch.Infrastructure/Persistence/Migrations/20261013000100_AddOutboxTraceContext.cs",
            IsOutboxTraceContextDispatchSource);
        VerifyLaneSource(
            root,
            "Dispatch",
            AddOperatorOwnerOutboxExecutor.MigrationId,
            "src/Modules/Dispatch/Dispatch.Infrastructure/Persistence/Migrations/20261003000100_AddOperatorOwnerOutboxExecutor.cs",
            IsOperatorOwnerOutboxSource);
        VerifyIncidentsSource(
            root,
            AllowDispatchDecidedNextAction.MigrationId,
            "src/Modules/Incidents/Incidents.Infrastructure/Persistence/Migrations/20261011000100_AllowDispatchDecidedNextAction.cs",
            IsIncidentDispatchDecisionSource);
        VerifyIncidentsSource(
            root,
            IndexIncidentEvidenceByOrderProof.MigrationId,
            "src/Modules/Incidents/Incidents.Infrastructure/Persistence/Migrations/20260927000100_IndexIncidentEvidenceByOrderProof.cs",
            IsIncidentEvidenceIndexSource);

        return result;
    }

    public async Task<IReadOnlyList<ModuleMigrationState>> PlanAsync(
        string connectionString,
        CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        var result = new List<ModuleMigrationState>();
        foreach (var contract in Contracts)
        {
            result.Add(await ReadStateAsync(connection, contract, cancellationToken));
        }

        return result;
    }

    public async Task ApplyAsync(string connectionString, CancellationToken cancellationToken,
        bool azureOwnershipBridge = false)
    {
        var before = await PlanAsync(connectionString, cancellationToken);
        var drift = before.FirstOrDefault(state => state.Status == "DRIFT");
        if (drift is not null)
        {
            throw new InvalidOperationException($"Migration history drift detected for {drift.Module}.");
        }

        if (before.Single(state => state.Module == "Identity").Status == "PENDING")
        {
            await MigrateIdentityAsync(connectionString, cancellationToken, azureOwnershipBridge);
        }

        if (before.Single(state => state.Module == "Organizations").Status == "PENDING")
        {
            await MigrateOrganizationsAsync(connectionString, cancellationToken, azureOwnershipBridge);
        }
        if (before.Single(state => state.Module == "Locations").Status == "PENDING")
        {
            await MigrateLocationsAsync(connectionString, cancellationToken);
        }
        if (before.Single(state => state.Module == "Drivers").Status == "PENDING")
        {
            await MigrateDriversAsync(connectionString, cancellationToken);
        }
        if (before.Single(state => state.Module == "Pricing").Status == "PENDING")
        {
            await MigratePricingAsync(connectionString, cancellationToken, azureOwnershipBridge);
        }
        if (before.Single(state => state.Module == "Orders").Status == "PENDING")
        {
            await MigrateOrdersAsync(connectionString, cancellationToken, azureOwnershipBridge);
        }
        if (before.Single(state => state.Module == "Dispatch").Status == "PENDING")
        {
            await MigrateDispatchAsync(connectionString, cancellationToken, azureOwnershipBridge);
        }
        if (before.Single(state => state.Module == "Custody").Status == "PENDING")
        {
            await MigrateCustodyAsync(connectionString, cancellationToken, azureOwnershipBridge);
        }
        if (before.Single(state => state.Module == "Incidents").Status == "PENDING")
        {
            await MigrateIncidentsAsync(connectionString, cancellationToken);
        }
        if (before.Single(state => state.Module == "Finance").Status == "PENDING")
        {
            await MigrateFinanceAsync(connectionString, cancellationToken);
        }
        if (before.Single(state => state.Module == "Notifications").Status == "PENDING")
        {
            await MigrateNotificationsAsync(connectionString, cancellationToken, azureOwnershipBridge);
        }
        if (before.Single(state => state.Module == "DataProtection").Status == "PENDING")
        {
            await MigrateDataProtectionAsync(connectionString, cancellationToken);
        }
        if (before.Single(state => state.Module == "PlatformEvolution").Status == "PENDING")
        {
            await MigratePlatformEvolutionAsync(connectionString, cancellationToken);
        }
        await AssertAsync(connectionString, cancellationToken);
    }

    public async Task<IReadOnlyList<ModuleMigrationState>> AssertAsync(
        string connectionString,
        CancellationToken cancellationToken)
    {
        var states = await PlanAsync(connectionString, cancellationToken);
        var invalid = states.FirstOrDefault(state => state.Status != "APPLIED");
        if (invalid is not null)
        {
            throw new InvalidOperationException(
                $"Expected {invalid.Module} migration {invalid.MigrationId} to be applied; detected {invalid.Status}.");
        }

        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        foreach (var contract in Contracts)
        {
            await using var command = new NpgsqlCommand(
                """
                SELECT pg_get_userbyid(c.relowner)
                FROM pg_class c
                JOIN pg_namespace n ON n.oid = c.relnamespace
                WHERE n.nspname='platform' AND c.relname=@history_table;
                """,
                connection);
            command.Parameters.AddWithValue("history_table", contract.HistoryTable);
            var owner = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken),
                System.Globalization.CultureInfo.InvariantCulture);
            if (owner != "paqueteria_migrator")
            {
                throw new InvalidOperationException(
                    $"platform.{contract.HistoryTable} must be owned by paqueteria_migrator; detected {owner ?? "missing"}.");
            }
        }

        await AssertDataProtectionKeyRingAsync(connection, cancellationToken);
        return states;
    }

    /// <summary>
    /// SCL-001: the applied Data Protection lane has to leave a shared key ring that the migrator
    /// owns and that both runtime roles can read and append to, otherwise API and Worker replicas
    /// silently fall back to per-node key material.
    /// </summary>
    private static async Task AssertDataProtectionKeyRingAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            $"""
            SELECT pg_get_userbyid(c.relowner),
                   c.relrowsecurity AND c.relforcerowsecurity,
                   (SELECT count(*)::integer
                    FROM aclexplode(COALESCE(c.relacl, acldefault('r', c.relowner))) acl
                    JOIN pg_roles grantee ON grantee.oid = acl.grantee
                    WHERE grantee.rolname IN ('paqueteria_app','paqueteria_worker')
                      AND acl.privilege_type IN ('SELECT','INSERT'))
            FROM pg_class c
            JOIN pg_namespace n ON n.oid = c.relnamespace
            WHERE n.nspname='{PlatformDataProtectionSchema.Schema}'
              AND c.relname='{PlatformDataProtectionSchema.Table}';
            """,
            connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new InvalidOperationException(
                $"{PlatformDataProtectionSchema.QualifiedTable} is missing after the Data Protection migration lane.");
        }

        var owner = reader.GetString(0);
        var forcedRowLevelSecurity = reader.GetBoolean(1);
        var runtimeGrants = reader.GetInt32(2);

        // SELECT and INSERT for paqueteria_app and paqueteria_worker: the ring is append-only at
        // runtime, so no replica may rewrite or revoke another replica's key material.
        if (owner != "paqueteria_migrator" || !forcedRowLevelSecurity || runtimeGrants != 4)
        {
            throw new InvalidOperationException(
                $"{PlatformDataProtectionSchema.QualifiedTable} must be owned by paqueteria_migrator, force row " +
                $"level security and grant SELECT and INSERT to both runtime roles; detected owner={owner}, " +
                $"forced_rls={forcedRowLevelSecurity}, runtime_grants={runtimeGrants}.");
        }
    }

    private static async Task<ModuleMigrationState> ReadStateAsync(
        NpgsqlConnection connection,
        (string Module, string HistoryTable, string MigrationId, string SourcePath) contract,
        CancellationToken cancellationToken)
    {
        await using var existsCommand = new NpgsqlCommand(
            "SELECT to_regclass('platform.' || @history_table)::text;",
            connection);
        existsCommand.Parameters.AddWithValue("history_table", contract.HistoryTable);
        var exists = await existsCommand.ExecuteScalarAsync(cancellationToken);
        if (exists is null or DBNull)
        {
            return new ModuleMigrationState(contract.Module, $"platform.{contract.HistoryTable}", contract.MigrationId, "PENDING");
        }

        await using var historyCommand = new NpgsqlCommand(
            $"SELECT \"MigrationId\" FROM platform.\"{contract.HistoryTable}\" ORDER BY \"MigrationId\";",
            connection);
        var ids = new List<string>();
        await using var reader = await historyCommand.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetString(0));
        }

        string[] expectedIds = contract.Module switch
        {
            "Locations" =>
                [
                    AdoptCanonicalLocationsBaseline.MigrationId,
                    AddRecipientNoticeContact.MigrationId,
                    AddLocationPiiErasure.MigrationId,
                ],
            "Drivers" =>
                [
                    AdoptCanonicalDriversBaseline.MigrationId,
                    AdoptCanonicalDriverPositions.MigrationId,
                    AddDriverVoiceBridge.MigrationId,
                    AddInPersonDriverDocuments.MigrationId,
                ],
            "Pricing" =>
                [
                    AdoptCanonicalPricingBaseline.MigrationId,
                    AddMasterDataLoader.MigrationId,
                    VersionPricingPolicyPerOrganization.MigrationId,
                    StoreTariffPolicyVersionInMasterDataLoader.MigrationId,
                    HardenMasterDataLoaderOperatorBoundary.MigrationId,
                    RequireVatIncludedTariffsInMasterDataLoader.MigrationId,
                    RequireMazatlanTimeZoneInMasterDataLoader.MigrationId,
                    ResolveDriverIdentitySubjectInMasterDataLoader.MigrationId,
                ],
            "Orders" =>
                [
                    AdoptCanonicalOrdersBaseline.MigrationId,
                    AddRealtimeResynchronizationCursor.MigrationId,
                    AddOrderLifecycleFinalizationExecutor.MigrationId,
                    AddTrackingLinkGenerations.MigrationId,
                    AddOrderServiceWindow.MigrationId,
                    AddOrderAutoCloseDiscovery.MigrationId,
                    AddOrderReadIndexes.MigrationId,
                    AddRecipientNoticeConsents.MigrationId,
                    AddOrderTransitionReasons.MigrationId,
                ],
            "Notifications" =>
                [
                    AddTenantSafeOutboxNotifications.MigrationId,
                    RouteExternalOfferRealtime.MigrationId,
                    RouteManualRouteRealtime.MigrationId,
                    AddDispatchOutboxLane.MigrationId,
                    FailAmbiguousWhatsAppNotifications.MigrationId,
                    FailStaleWhatsAppNotificationLeases.MigrationId,
                    AddRealtimeDispatcherRole.MigrationId,
                    CarryOutboxTraceContext.MigrationId,
                    AddRecipientNoticeLane.MigrationId,
                    AddRecipientNoticeCounts.MigrationId,
                    AddRecipientNoticeReceipts.MigrationId,
                ],
            "Identity" =>
                [AdoptCanonicalIdentityBaseline.MigrationId, AddBffSessionStore.MigrationId],
            "Custody" =>
                [
                    AdoptCanonicalCustodyProofsBaseline.MigrationId,
                    AddOperationalCleanupExecutor.MigrationId,
                    AddBffSessionPurge.MigrationId,
                    AddProofObjectErasures.MigrationId,
                ],
            "Organizations" =>
                [
                    AdoptCanonicalOrganizationsBaseline.MigrationId,
                    AddSelfServiceRegistration.MigrationId,
                    AddPendingMemberships.MigrationId,
                    VersionDispatchPoliciesPerOrganization.MigrationId,
                    AddPrivacyRetentionDiscovery.MigrationId,
                ],
            "Incidents" =>
                [
                    AdoptCanonicalIncidentsBaseline.MigrationId,
                    IndexIncidentEvidenceByOrderProof.MigrationId,
                    AllowDispatchDecidedNextAction.MigrationId,
                    AddIncidentResolutionReason.MigrationId,
                ],
            "Dispatch" =>
                [
                    AdoptCanonicalDispatchAssignmentsBaseline.MigrationId,
                    AddOperatorOwnerOutboxExecutor.MigrationId,
                    AddOutboxTraceContext.MigrationId,
                    AddAssignmentReadIndexes.MigrationId,
                ],
            "DataProtection" =>
                [AddDistributedDataProtectionKeyRing.MigrationId],
            "PlatformEvolution" =>
                [ApplyPilotContractDeltas.MigrationId, BoundTrackingLinksToOrderLifecycle.MigrationId],
            _ => [contract.MigrationId],
        };
        var status = ids.SequenceEqual(expectedIds, StringComparer.Ordinal)
            ? "APPLIED"
            : ids.Count < expectedIds.Length &&
                ids.SequenceEqual(expectedIds.Take(ids.Count), StringComparer.Ordinal)
                ? "PENDING"
                : "DRIFT";
        return new ModuleMigrationState(contract.Module, $"platform.{contract.HistoryTable}", contract.MigrationId, status);
    }

    /// <summary>NTF-RECIPIENT-NOTICES-2026-10-20 (AI-08 NTF-002): the four recipient contact columns and their two checks
    /// only; the rollback is guarded by <c>NTF002_DOWNGRADE_BLOCKED_DATA_PRESENT</c> and drops no table, role, function,
    /// policy or row.</summary>
    private static bool IsRecipientNoticeContactSource(string source) =>
        source.Contains(AddRecipientNoticeContact.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AddRecipientNoticeContact.DowngradeBlockedMessage, StringComparison.Ordinal) &&
        source.Contains("ALTER TABLE locations.locations", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE locations", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT ", StringComparison.Ordinal) &&
        !source.Contains("REVOKE ", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>RETENTION-DELETIONS-2026-12-26 (AI-08 OPS-006 part C): the nullable address and key version, the erasure
    /// time, its check and the index of the rows not erased only; the rollback is guarded by
    /// <c>OPS006_LOCATION_ERASURE_DOWNGRADE_BLOCKED_DATA_PRESENT</c>, drops that one index and no table, role, function,
    /// policy or row.</summary>
    private static bool IsLocationPiiErasureSource(string source) =>
        source.Contains(AddLocationPiiErasure.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AddLocationPiiErasure.DowngradeBlockedMessage, StringComparison.Ordinal) &&
        source.Contains("ALTER TABLE locations.locations", StringComparison.Ordinal) &&
        source.Split("DROP INDEX", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("DROP INDEX locations.locations_owner_unerased_idx;", StringComparison.Ordinal) &&
        !source.Contains("drop index", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE locations", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT ", StringComparison.Ordinal) &&
        !source.Contains("REVOKE ", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>DRV-DOC-001-IN-PERSON-2026-11-02: the evidence kind, the review columns and the five checks of
    /// drivers.driver_documents only; the rollback is guarded by <c>DRVDOC001_DOWNGRADE_BLOCKED_DATA_PRESENT</c> and drops
    /// no table, role, function, policy, index or row.</summary>
    private static bool IsInPersonDriverDocumentsSource(string source) =>
        source.Contains(AddInPersonDriverDocuments.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AddInPersonDriverDocuments.DowngradeBlockedMessage, StringComparison.Ordinal) &&
        source.Contains("ALTER TABLE drivers.driver_documents", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE drivers", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT ", StringComparison.Ordinal) &&
        !source.Contains("REVOKE ", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>VOICE-001-MASKED-CALLS-2026-10-11: the driver phone columns and the recipient call request table only;
    /// the rollback is guarded by <c>VOICE001_DOWNGRADE_BLOCKED_DATA_PRESENT</c> and drops exactly that table.</summary>
    private static bool IsDriverVoiceBridgeSource(string source) =>
        source.Contains(AddDriverVoiceBridge.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AddDriverVoiceBridge.DowngradeBlockedMessage, StringComparison.Ordinal) &&
        source.Split("DROP TABLE", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("DROP TABLE drivers.recipient_call_requests;", StringComparison.Ordinal) &&
        source.Contains("FORCE ROW LEVEL SECURITY;", StringComparison.Ordinal) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE drivers", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE drivers", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT ", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>RTM-API-REALTIME-DISPATCHER-ROLE-2026-10-12: only the realtime dispatcher role (created idempotently, never
    /// dropped), its exact grants and their verification; the rollback revokes those grants and nothing else. No function,
    /// table, policy, column or row is created, replaced, dropped, deleted or rewritten.</summary>
    private static bool IsRealtimeDispatcherRoleSource(string source) =>
        source.Contains(AddRealtimeDispatcherRole.DecisionId, StringComparison.Ordinal) &&
        source.Contains("NTF-001 rollback blocked", StringComparison.Ordinal) &&
        source.Contains("CREATE ROLE paqueteria_realtime NOLOGIN NOBYPASSRLS;", StringComparison.Ordinal) &&
        source.Contains("still holds privileges after the RTM-API-REALTIME-DISPATCHER-ROLE rollback", StringComparison.Ordinal) &&
        !source.Contains(" BYPASSRLS", StringComparison.Ordinal) &&
        !source.Contains("CREATE FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE OR REPLACE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ALTER TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ALTER FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ROW LEVEL SECURITY;", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE platform", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("WITH GRANT OPTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>An earlier Notifications lane migration that must keep the NTF-001 fail-closed shape.</summary>
    private static void VerifyNotificationsSource(string root, string migrationId, string sourcePath)
    {
        var path = Path.Combine(root, sourcePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            throw new BaselineVerificationException("Notifications evolution migration is missing.");
        }

        var source = File.ReadAllText(path);
        if (!source.Contains(migrationId, StringComparison.Ordinal) ||
            !source.Contains("NTF-001 rollback blocked", StringComparison.Ordinal) ||
            source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase))
        {
            throw new BaselineVerificationException(
                "Notifications evolution migration is destructive or has an unexpected identifier.");
        }
    }

    /// <summary>OPS-003-CLEANUP-ROLE (Custody lane): the BFF session purge adds one cleanup function and its grants; every
    /// purged row is a lifecycle fact, so its rollback fails closed and drops no table or role.</summary>
    private static bool IsBffSessionPurgeSource(string source) =>
        source.Contains("OPS003_BFF_SESSION_PURGE_DOWNGRADE_NOT_SUPPORTED", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>RETENTION-DELETIONS-2026-12-26 (Custody lane, AI-08 OPS-006 part D): one new append-only table,
    /// <c>custody.proof_object_erasures</c>, with FORCE RLS, its one policy, its consistency trigger and function, the
    /// AI-06 append-only trigger and exactly SELECT and INSERT for paqueteria_worker and SELECT for paqueteria_app; its
    /// rollback refuses while any record exists and otherwise drops only that table and function. No other table, column,
    /// role or row is added, dropped or rewritten, and no role gains UPDATE, DELETE, a grant option or a definer
    /// routine.</summary>
    private static bool IsProofObjectErasuresSource(string source) =>
        source.Contains(AddProofObjectErasures.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AddProofObjectErasures.DowngradeBlockedMessage, StringComparison.Ordinal) &&
        source.Contains("ADD CONSTRAINT proof_object_erasures_downgrade_guard CHECK (false);", StringComparison.Ordinal) &&
        source.Split("CREATE TABLE", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("CREATE TABLE custody.proof_object_erasures (", StringComparison.Ordinal) &&
        source.Split("CREATE FUNCTION", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("CREATE FUNCTION custody.check_proof_object_erasure() RETURNS trigger", StringComparison.Ordinal) &&
        source.Split("DROP TABLE", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("DROP TABLE custody.proof_object_erasures;", StringComparison.Ordinal) &&
        source.Split("DROP FUNCTION", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("DROP FUNCTION custody.check_proof_object_erasure();", StringComparison.Ordinal) &&
        source.Contains("FOR EACH ROW EXECUTE FUNCTION platform.reject_runtime_mutation();", StringComparison.Ordinal) &&
        source.Contains("GRANT SELECT,INSERT ON custody.proof_object_erasures TO paqueteria_worker;", StringComparison.Ordinal) &&
        source.Contains("GRANT SELECT ON custody.proof_object_erasures TO paqueteria_app;", StringComparison.Ordinal) &&
        source.Split("GRANT ", StringSplitOptions.None).Length - 1 == 2 &&
        !source.Contains("SECURITY DEFINER", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE OR REPLACE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("BYPASSRLS", StringComparison.Ordinal) &&
        !source.Contains("NO FORCE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DISABLE ROW LEVEL SECURITY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE custody", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT UPDATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT DELETE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("WITH GRANT OPTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (Orders lane, AI-08 OPS-006 part G): one new table,
    /// <c>orders.order_transition_reasons</c>, with its one index, FORCE RLS, its one owner policy, its consistency trigger
    /// and function, the AI-06 update guard and exactly INSERT for paqueteria_app and SELECT on the three identifiers and
    /// DELETE for paqueteria_worker; its rollback refuses while any row exists and otherwise drops only that table and
    /// function. No other table, column, role or row is added, dropped or rewritten, and no role gains UPDATE, a grant
    /// option, a definer routine or a read of the ciphertext.</summary>
    private static bool IsOrderTransitionReasonsSource(string source) =>
        source.Contains(AddOrderTransitionReasons.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AddOrderTransitionReasons.DowngradeBlockedMessage, StringComparison.Ordinal) &&
        source.Contains("ADD CONSTRAINT order_transition_reasons_downgrade_guard CHECK (false);", StringComparison.Ordinal) &&
        source.Split("CREATE TABLE", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("CREATE TABLE orders.order_transition_reasons (", StringComparison.Ordinal) &&
        // The one index statement, and the same index as pg_get_indexdef renders it in the step's own verification.
        source.Split("CREATE INDEX", StringSplitOptions.None).Length - 1 == 2 &&
        source.Contains(
            "CREATE INDEX order_transition_reasons_tenant_order_idx ON orders.order_transition_reasons(owner_org_id,order_id);",
            StringComparison.Ordinal) &&
        source.Contains(
            "\"order_transition_reasons_tenant_order_idx:CREATE INDEX order_transition_reasons_tenant_order_idx ON orders.order_transition_reasons USING btree (owner_org_id, order_id)\"",
            StringComparison.Ordinal) &&
        source.Split("CREATE FUNCTION", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("CREATE FUNCTION orders.check_order_transition_reason() RETURNS trigger", StringComparison.Ordinal) &&
        source.Split("DROP TABLE", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("DROP TABLE orders.order_transition_reasons;", StringComparison.Ordinal) &&
        source.Split("DROP FUNCTION", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("DROP FUNCTION orders.check_order_transition_reason();", StringComparison.Ordinal) &&
        source.Contains(
            "CREATE TRIGGER order_transition_reasons_no_update BEFORE UPDATE ON orders.order_transition_reasons",
            StringComparison.Ordinal) &&
        source.Contains("FOR EACH ROW EXECUTE FUNCTION platform.reject_runtime_mutation();", StringComparison.Ordinal) &&
        source.Contains("GRANT INSERT ON orders.order_transition_reasons TO paqueteria_app;", StringComparison.Ordinal) &&
        source.Contains(
            "GRANT SELECT (order_event_id,order_id,owner_org_id) ON orders.order_transition_reasons TO paqueteria_worker;",
            StringComparison.Ordinal) &&
        source.Contains("GRANT DELETE ON orders.order_transition_reasons TO paqueteria_worker;", StringComparison.Ordinal) &&
        source.Split("GRANT ", StringSplitOptions.None).Length - 1 == 3 &&
        source.Split("GRANT DELETE", StringSplitOptions.None).Length - 1 == 1 &&
        !source.Contains("SECURITY DEFINER", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE OR REPLACE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("BYPASSRLS", StringComparison.Ordinal) &&
        !source.Contains("NO FORCE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DISABLE ROW LEVEL SECURITY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE orders", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT UPDATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("WITH GRANT OPTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>NTF-RECIPIENT-NOTICES-2026-10-20 (Orders lane, AI-08 NTF-004): one new append-only table,
    /// <c>orders.recipient_notice_consents</c>, with FORCE RLS, its tenant policy, the AI-06 append-only trigger and exactly
    /// SELECT and INSERT for paqueteria_app and SELECT for paqueteria_worker; its rollback refuses while any consent exists
    /// and otherwise drops only that table. No other table, column, role, function or row is added, dropped or rewritten,
    /// and no role gains UPDATE, DELETE or a grant option.</summary>
    private static bool IsRecipientNoticeConsentsSource(string source) =>
        source.Contains(AddRecipientNoticeConsents.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AddRecipientNoticeConsents.DowngradeBlockedMessage, StringComparison.Ordinal) &&
        source.Contains("ADD CONSTRAINT recipient_notice_consents_downgrade_guard CHECK (false);", StringComparison.Ordinal) &&
        source.Split("CREATE TABLE", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("CREATE TABLE orders.recipient_notice_consents (", StringComparison.Ordinal) &&
        source.Split("DROP TABLE", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("DROP TABLE orders.recipient_notice_consents;", StringComparison.Ordinal) &&
        source.Contains("FOR EACH ROW EXECUTE FUNCTION platform.reject_runtime_mutation();", StringComparison.Ordinal) &&
        source.Contains("GRANT SELECT,INSERT ON orders.recipient_notice_consents TO paqueteria_app;", StringComparison.Ordinal) &&
        source.Contains("GRANT SELECT ON orders.recipient_notice_consents TO paqueteria_worker;", StringComparison.Ordinal) &&
        source.Split("GRANT ", StringSplitOptions.None).Length - 1 == 2 &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE OR REPLACE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("BYPASSRLS", StringComparison.Ordinal) &&
        !source.Contains("NO FORCE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DISABLE ROW LEVEL SECURITY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DISABLE TRIGGER", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("WITH GRANT OPTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT UPDATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT DELETE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE orders", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>DP-INDEXES-ORDERS-DISPATCH-2026-10-20 (Orders lane): only the four read indexes (G3, and the two order list
    /// parts of I1), created with a plain CREATE INDEX IF NOT EXISTS in the lane's transaction (never CONCURRENTLY); the
    /// rollback drops exactly those four indexes. No table, column, constraint, policy, grant, function, role or row is
    /// added, dropped or rewritten.</summary>
    private static bool IsOrderReadIndexesSource(string source) =>
        source.Contains(AddOrderReadIndexes.DecisionId, StringComparison.Ordinal) &&
        source.Contains("DROP INDEX IF EXISTS orders.order_events_actor_status_time_idx;", StringComparison.Ordinal) &&
        source.Contains("DROP INDEX IF EXISTS orders.orders_price_review_idx;", StringComparison.Ordinal) &&
        source.Contains("DROP INDEX IF EXISTS orders.orders_owner_created_idx;", StringComparison.Ordinal) &&
        source.Contains("DROP INDEX IF EXISTS orders.orders_operator_created_idx;", StringComparison.Ordinal) &&
        IsReadIndexesOnlySource(source, indexes: 4);

    /// <summary>DP-INDEXES-ORDERS-DISPATCH-2026-10-20 (Dispatch lane): only the two read indexes, created with a plain
    /// CREATE INDEX IF NOT EXISTS in the lane's transaction (never CONCURRENTLY); the rollback drops exactly those two
    /// indexes. No table, column, constraint, policy, grant, function, role or row is added, dropped or rewritten.</summary>
    private static bool IsAssignmentReadIndexesSource(string source) =>
        source.Contains(AddAssignmentReadIndexes.DecisionId, StringComparison.Ordinal) &&
        source.Contains("DROP INDEX IF EXISTS dispatch.assignments_driver_open_idx;", StringComparison.Ordinal) &&
        source.Contains("DROP INDEX IF EXISTS dispatch.assignments_order_driver_idx;", StringComparison.Ordinal) &&
        IsReadIndexesOnlySource(source, indexes: 2);

    /// <summary>The shape both DP-INDEXES-ORDERS-DISPATCH steps share: its indexes created, the same number dropped,
    /// nothing else.</summary>
    private static bool IsReadIndexesOnlySource(string source, int indexes) =>
        source.Split("CREATE INDEX IF NOT EXISTS", StringSplitOptions.None).Length - 1 == indexes &&
        source.Split("DROP ", StringSplitOptions.None).Length - 1 == indexes &&
        source.Split("DROP INDEX IF EXISTS", StringSplitOptions.None).Length - 1 == indexes &&
        !source.Contains("INDEX CONCURRENTLY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE UNIQUE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ALTER ", StringComparison.Ordinal) &&
        !source.Contains("CREATE TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE OR REPLACE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT ", StringComparison.Ordinal) &&
        !source.Contains("REVOKE ", StringComparison.Ordinal) &&
        !source.Contains("SET ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("SET LOCAL ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE orders", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE dispatch", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>ORD-AUTO-CLOSE-2026-10-10: only the auto-close executor, its two column grants and its read-only
    /// discovery function; the rollback drops exactly that function and nothing else.</summary>
    private static bool IsOrderAutoCloseSource(string source) =>
        source.Contains(AddOrderAutoCloseDiscovery.DecisionId, StringComparison.Ordinal) &&
        source.Contains("DROP FUNCTION IF EXISTS {{FunctionSignature}};", StringComparison.Ordinal) &&
        source.Split("DROP FUNCTION", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("ORD_AUTO_CLOSE_LIMIT_OUT_OF_RANGE", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ROW LEVEL SECURITY;", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE orders", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>ORD-SERVICE-WINDOW-OPTIONAL-2026-10-02: the step only adds the two nullable service window columns and
    /// their check (or adopts the AI-06 ones); dropping them would erase committed delivery windows, so its rollback
    /// fails closed.</summary>
    private static bool IsOrderServiceWindowSource(string source) =>
        source.Contains("ORD_SERVICE_WINDOW_DOWNGRADE_NOT_SUPPORTED", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE orders", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    private static void VerifyOrdersSource(string root, string migrationId, string sourcePath, Func<string, bool> isValid)
    {
        var path = Path.Combine(root, sourcePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            throw new BaselineVerificationException("Orders evolution migration is missing.");
        }

        var source = File.ReadAllText(path);
        if (!source.Contains(migrationId, StringComparison.Ordinal) || !isValid(source))
        {
            throw new BaselineVerificationException(
                "Orders evolution migration is destructive or has an unexpected identifier.");
        }
    }

    /// <summary>DSP-OPERATOR-OWNER-OUTBOX-DEFINER-2026-10-03: only the operator outbox executor, its exact column
    /// grants and its two functions; the rollback drops exactly those two functions and nothing else.</summary>
    private static bool IsOperatorOwnerOutboxSource(string source) =>
        source.Contains(AddOperatorOwnerOutboxExecutor.DecisionId, StringComparison.Ordinal) &&
        source.Contains("DROP FUNCTION IF EXISTS {{OutboxFunctionSignature}};", StringComparison.Ordinal) &&
        source.Contains("DROP FUNCTION IF EXISTS {{AuditFunctionSignature}};", StringComparison.Ordinal) &&
        source.Split("DROP FUNCTION", StringSplitOptions.None).Length - 1 == 2 &&
        source.Contains("DSP_OPERATOR_OWNER_CONTEXT_REFUSED", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ROW LEVEL SECURITY;", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE platform", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>OBS-003-OUTBOX-TRACE-CONTEXT-2026-10-13 (Dispatch lane): the nullable trace_parent column and its check on
    /// both outbox tables, one executor column grant and the operator outbox definer derived from the published one; the
    /// rollback is ordered after the Notifications step and drops exactly the two columns and their checks. No table,
    /// role, function, policy or row is dropped, deleted or rewritten.</summary>
    private static bool IsOutboxTraceContextDispatchSource(string source) =>
        source.Contains(AddOutboxTraceContext.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AddOutboxTraceContext.DowngradeOrderRefused, StringComparison.Ordinal) &&
        source.Contains("AddOperatorOwnerOutboxExecutor.OutboxFunctionSql", StringComparison.Ordinal) &&
        source.Contains("GRANT INSERT (trace_parent) ON platform.outbox_events TO paqueteria_operator_outbox_executor;", StringComparison.Ordinal) &&
        source.Split("DROP COLUMN", StringSplitOptions.None).Length - 1 == 2 &&
        source.Contains("ALTER TABLE platform.outbox_events DROP COLUMN IF EXISTS trace_parent;", StringComparison.Ordinal) &&
        source.Contains("ALTER TABLE platform.location_outbox_events DROP COLUMN IF EXISTS trace_parent;", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ROW LEVEL SECURITY;", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE platform", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("WITH GRANT OPTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>NTF-RECIPIENT-NOTICES-2026-10-20 (Notifications lane, AI-08 NTF-003): the recipient notice lane step. Its only
    /// table drop is the opt-out store it creates, its only row deletion is the recipient notice templates it provisions
    /// (behind the data guard of its rollback), no role is created or dropped and no runtime role gains a table
    /// privilege.</summary>
    private static bool IsRecipientNoticeLaneSource(string source) =>
        source.Contains(AddRecipientNoticeLane.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AddRecipientNoticeLane.DowngradeBlockedMessage, StringComparison.Ordinal) &&
        source.Contains("NTF-001 rollback blocked", StringComparison.Ordinal) &&
        source.Contains("AddTenantSafeOutboxNotifications.UpSql", StringComparison.Ordinal) &&
        source.Contains("CarryOutboxTraceContext.EmitSql", StringComparison.Ordinal) &&
        source.Contains("FORCE ROW LEVEL SECURITY;", StringComparison.Ordinal) &&
        source.Contains("REVOKE ALL ON notifications.recipient_opt_outs FROM PUBLIC,paqueteria_app,paqueteria_worker;", StringComparison.Ordinal) &&
        source.Split("DROP TABLE", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("DROP TABLE notifications.recipient_opt_outs;", StringComparison.Ordinal) &&
        source.Split("DELETE FROM", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("DELETE FROM notifications.notification_templates WHERE template_key IN (", StringComparison.Ordinal) &&
        !source.Contains("CREATE ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("BYPASSRLS", StringComparison.Ordinal) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("WITH GRANT OPTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TO paqueteria_app", StringComparison.Ordinal) &&
        !source.Contains("GRANT INSERT", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT UPDATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>NTF-RECIPIENT-NOTICE-CAPS-2026-10-23 (Notifications lane, AI-08 NTF-005): one read-only SECURITY DEFINER
    /// count function and two partial indexes; its rollback drops only those. No table, column, constraint, row or role is
    /// added, dropped, deleted or rewritten, and no runtime role gains a table privilege.</summary>
    private static bool IsRecipientNoticeCountsSource(string source) =>
        source.Contains(AddRecipientNoticeCounts.DecisionId, StringComparison.Ordinal) &&
        source.Contains("NTF-001 rollback blocked", StringComparison.Ordinal) &&
        source.Contains("GRANT EXECUTE ON FUNCTION security.read_recipient_notice_counts(uuid,uuid) TO paqueteria_worker;", StringComparison.Ordinal) &&
        source.Split("DROP FUNCTION", StringSplitOptions.None).Length - 1 == 1 &&
        source.Split("DROP INDEX", StringSplitOptions.None).Length - 1 == 2 &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE ", StringComparison.Ordinal) &&
        !source.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ALTER TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("POLICY", StringComparison.Ordinal) &&
        !source.Contains("BYPASSRLS", StringComparison.Ordinal) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("WITH GRANT OPTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TO paqueteria_app", StringComparison.Ordinal) &&
        !source.Contains("GRANT SELECT", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT INSERT", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT UPDATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>NTF-RECIPIENT-NOTICE-RECEIPTS-2026-10-25 (Notifications lane, AI-08 NTF-006): the receipt executor, created
    /// idempotently as NOLOGIN BYPASSRLS and never dropped, the automatic-reply store (its only table drop, behind the
    /// data guard of its rollback), the five executor functions (EXECUTE for paqueteria_app or paqueteria_worker only) and
    /// the executor's exact column grants, revoked by the rollback. No policy, no row deletion or rewrite, no grant option
    /// and no table privilege for a runtime role.</summary>
    private static bool IsRecipientNoticeReceiptsSource(string source) =>
        source.Contains(AddRecipientNoticeReceipts.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AddRecipientNoticeReceipts.DowngradeBlockedMessage, StringComparison.Ordinal) &&
        source.Contains("NTF-001 rollback blocked", StringComparison.Ordinal) &&
        source.Contains("CREATE ROLE paqueteria_notification_receipt_executor NOLOGIN BYPASSRLS;", StringComparison.Ordinal) &&
        source.Contains("EXCEPTION WHEN duplicate_object THEN NULL;", StringComparison.Ordinal) &&
        source.Contains("REVOKE paqueteria_notification_receipt_executor FROM paqueteria_app, paqueteria_worker, paqueteria_realtime;", StringComparison.Ordinal) &&
        source.Contains("REVOKE ALL ON notifications.recipient_auto_replies FROM PUBLIC,paqueteria_app,paqueteria_worker;", StringComparison.Ordinal) &&
        source.Contains("FORCE ROW LEVEL SECURITY;", StringComparison.Ordinal) &&
        source.Split("DROP TABLE", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains("DROP TABLE notifications.recipient_auto_replies;", StringComparison.Ordinal) &&
        source.Split("CREATE ROLE", StringSplitOptions.None).Length - 1 == 1 &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ALTER TABLE notifications.notifications", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE notifications.recipient_opt_outs", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("WITH GRANT OPTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains(" ON notifications.notifications TO paqueteria_app", StringComparison.Ordinal) &&
        !source.Contains(" ON notifications.recipient_auto_replies TO paqueteria_app", StringComparison.Ordinal) &&
        !source.Contains(" ON notifications.recipient_auto_replies TO paqueteria_worker", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>OBS-003-OUTBOX-TRACE-CONTEXT-2026-10-13 (Notifications lane): only the two outbox writer bodies, derived
    /// from the published NTF-001 ones; its rollback restores them. No grant, table, column, role, function or row is
    /// added, dropped, deleted or rewritten.</summary>
    private static bool IsNotificationsTraceContextSource(string source) =>
        source.Contains(CarryOutboxTraceContext.DecisionId, StringComparison.Ordinal) &&
        source.Contains("NTF-001 rollback blocked", StringComparison.Ordinal) &&
        source.Contains("AddTenantSafeOutboxNotifications.UpSql", StringComparison.Ordinal) &&
        !source.Contains("DROP ", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ALTER TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ALTER FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("CREATE ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT EXECUTE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("REVOKE EXECUTE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE platform", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>An earlier migration of a lane, held to the rule that applied when it was the lane's latest.</summary>
    private static void VerifyLaneSource(
        string root, string module, string migrationId, string sourcePath, Func<string, bool> isValid)
    {
        var path = Path.Combine(root, sourcePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            throw new BaselineVerificationException($"{module} evolution migration is missing.");
        }

        var source = File.ReadAllText(path);
        if (!source.Contains(migrationId, StringComparison.Ordinal) || !isValid(source))
        {
            throw new BaselineVerificationException(
                $"{module} evolution migration is destructive or has an unexpected identifier.");
        }
    }

    /// <summary>MDM-001-OPERATOR-LOADER: only the two master-data roles, their grants and the loader function;
    /// its rollback removes only the function. Loaded rows and audit rows stay.</summary>
    private static bool IsMasterDataLoaderSource(string source) =>
        source.Contains("DROP FUNCTION IF EXISTS security.load_master_data(uuid,uuid,json,bytea,boolean)", StringComparison.Ordinal) &&
        source.Contains("MDM001_TENANT_CONTEXT_MISMATCH", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>PRC-POLICY-VERSION-PER-ORG: only policy_version and its checks on the canonical tariff rules, no
    /// row rewritten, and a rollback that refuses while any rule carries a version.</summary>
    private static bool IsPolicyVersionColumnSource(string source) =>
        source.Contains(VersionPricingPolicyPerOrganization.DowngradeBlocked, StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE pricing", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>PRC-POLICY-VERSION-PER-ORG x MDM-001: two column grants and the loader function derived from
    /// the published one; nothing dropped (except the ungated legacy jsonb overload, as the published step
    /// does), truncated, deleted or rewritten.</summary>
    private static bool IsPricingLoaderPolicyVersionSource(string source) =>
        IsPricingLoaderPolicyVersionSourceWithoutLegacyDrop(
            source.Replace(StoreTariffPolicyVersionInMasterDataLoader.LegacyOverloadDrop, string.Empty, StringComparison.Ordinal));

    private static bool IsPricingLoaderPolicyVersionSourceWithoutLegacyDrop(string source) =>
        source.Contains(StoreTariffPolicyVersionInMasterDataLoader.ImmutableVersionError, StringComparison.Ordinal) &&
        source.Contains("AddMasterDataLoader.UpSql", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE pricing", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>MDM-001 loader hardening (X1/X2): the platform-only operator reference table, its four
    /// executor column grants and the loader function derived from the previous one; nothing dropped (except
    /// the ungated legacy jsonb overload, as the published step does), truncated, deleted or rewritten.</summary>
    private static bool IsMasterDataLoaderHardeningSource(string source) =>
        IsMasterDataLoaderHardeningSourceWithoutLegacyDrop(
            source.Replace(StoreTariffPolicyVersionInMasterDataLoader.LegacyOverloadDrop, string.Empty, StringComparison.Ordinal));

    private static bool IsMasterDataLoaderHardeningSourceWithoutLegacyDrop(string source) =>
        source.Contains(HardenMasterDataLoaderOperatorBoundary.DeploymentPrincipalRefused, StringComparison.Ordinal) &&
        source.Contains("StoreTariffPolicyVersionInMasterDataLoader.FunctionSql", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE platform", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE pricing", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>GATE-011-VAT-INCLUDED-2026-09-29: the loader function derived from the hardened one by the
    /// reviewed VAT_INCLUDED edit, and nothing else: no grant, table, role, policy or row is dropped, deleted,
    /// truncated or rewritten, and no function is dropped.</summary>
    private static bool IsVatIncludedLoaderSource(string source) =>
        source.Contains(RequireVatIncludedTariffsInMasterDataLoader.TaxModeNotAllowed, StringComparison.Ordinal) &&
        source.Contains("HardenMasterDataLoaderOperatorBoundary.FunctionSql", StringComparison.Ordinal) &&
        !source.Contains("GRANT ", StringComparison.Ordinal) &&
        !source.Contains("REVOKE ", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE platform", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE pricing", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>MDM-001-DRIVER-SUB-2026-11-06: the loader function derived from the America/Mazatlan one by the
    /// reviewed driver-subject edits, plus exactly one grant (and its revocation in the rollback): SELECT
    /// (identity_subject) on identity.users to the executor. No other grant or revocation, and no table, role, policy
    /// or row is dropped, deleted, truncated or rewritten, and no function is dropped.</summary>
    private static bool IsDriverSubjectLoaderSource(string source) =>
        source.Contains(ResolveDriverIdentitySubjectInMasterDataLoader.DriverSubjectUnknown, StringComparison.Ordinal) &&
        source.Contains("RequireMazatlanTimeZoneInMasterDataLoader.FunctionSql", StringComparison.Ordinal) &&
        CountOf(source, "GRANT ") == 1 &&
        source.Contains("GRANT SELECT (identity_subject) ON identity.users TO paqueteria_master_data_executor;", StringComparison.Ordinal) &&
        CountOf(source, "REVOKE ") == 1 &&
        source.Contains("REVOKE SELECT (identity_subject) ON identity.users FROM paqueteria_master_data_executor;", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE platform", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE pricing", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE locations", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE identity", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE drivers", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    private static int CountOf(string source, string value)
    {
        var count = 0;
        for (var at = source.IndexOf(value, StringComparison.Ordinal); at >= 0;
             at = source.IndexOf(value, at + value.Length, StringComparison.Ordinal))
        {
            count++;
        }

        return count;
    }

    /// <summary>MDM-001-TZ-MAZATLAN-ONLY-2026-10-02: the loader function derived from the VAT_INCLUDED one by the
    /// reviewed America/Mazatlan edit, and nothing else: no grant, table, role, policy or row is dropped, deleted,
    /// truncated or rewritten, and no function is dropped.</summary>
    private static bool IsMazatlanTimeZoneLoaderSource(string source) =>
        source.Contains(RequireMazatlanTimeZoneInMasterDataLoader.TimeZoneNotInPilot, StringComparison.Ordinal) &&
        source.Contains("RequireVatIncludedTariffsInMasterDataLoader.FunctionSql", StringComparison.Ordinal) &&
        !source.Contains("GRANT ", StringComparison.Ordinal) &&
        !source.Contains("REVOKE ", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE platform", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE pricing", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE locations", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>
    /// Platform evolution steps change bootstrap function bodies, bootstrap column grants and indexes only. No
    /// table, role or row is created, dropped or rewritten in either direction.
    /// </summary>
    private static bool IsPlatformEvolutionSource(string source) =>
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE ", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>An earlier platform evolution migration that must keep its reviewed shape.</summary>
    private static void VerifyPlatformEvolutionSource(string root, string migrationId, string sourcePath)
    {
        var path = Path.Combine(root, sourcePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            throw new BaselineVerificationException("PlatformEvolution evolution migration is missing.");
        }

        var source = File.ReadAllText(path);
        if (!source.Contains(migrationId, StringComparison.Ordinal) || !IsPlatformEvolutionSource(source))
        {
            throw new BaselineVerificationException(
                "PlatformEvolution evolution migration is destructive or has an unexpected identifier.");
        }
    }

    /// <summary>An earlier Pricing lane migration that must keep its reviewed shape.</summary>
    private static void VerifyPricingSource(string root, string migrationId, string sourcePath, Func<string, bool> isValid)
    {
        var path = Path.Combine(root, sourcePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            throw new BaselineVerificationException("Pricing evolution migration is missing.");
        }

        var source = File.ReadAllText(path);
        if (!source.Contains(migrationId, StringComparison.Ordinal) || !isValid(source))
        {
            throw new BaselineVerificationException(
                "Pricing evolution migration is destructive or has an unexpected identifier.");
        }
    }

    /// <summary>REG-002: the lane adds organizations.pending_memberships (or adopts the AI-06 one) and four more
    /// registration-executor functions; its rollback removes only those functions.</summary>
    private static bool IsPendingMembershipsSource(string source) =>
        source.Contains("REG002_ADMIN_REQUIRED", StringComparison.Ordinal) &&
        source.Contains("DROP FUNCTION IF EXISTS security.apply_pending_memberships", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>POLICY-VERSIONS-PER-ORG-2026-10-02: only the two policy version columns and their checks on the
    /// canonical organizations table, no row rewritten, and a rollback that refuses while any organization
    /// carries a version other than the starting one.</summary>
    private static bool IsOrganizationPolicyVersionsSource(string source) =>
        source.Contains(VersionDispatchPoliciesPerOrganization.DowngradeBlocked, StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE organizations", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT ", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>RETENTION-DELETIONS-2026-12-26: only the retention executor, its one column grant and its read-only
    /// organization discovery function; the rollback drops exactly that function and nothing else.</summary>
    private static bool IsPrivacyRetentionDiscoverySource(string source) =>
        source.Contains(AddPrivacyRetentionDiscovery.DecisionId, StringComparison.Ordinal) &&
        source.Contains("DROP FUNCTION IF EXISTS {{FunctionSignature}};", StringComparison.Ordinal) &&
        source.Split("DROP FUNCTION", StringSplitOptions.None).Length - 1 == 1 &&
        source.Contains(AddPrivacyRetentionDiscovery.LimitOutOfRange, StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ROW LEVEL SECURITY;", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE organizations", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>INCIDENT-RESOLUTION-REASON-ERASABLE-2026-12-26: the two nullable resolution reason columns of
    /// incidents.incidents and their check only; the rollback is guarded by
    /// <c>INC_RESOLUTION_REASON_DOWNGRADE_BLOCKED_DATA_PRESENT</c>, drops exactly those two columns and that check, and no
    /// table, role, function, policy, index, trigger or row.</summary>
    private static bool IsIncidentResolutionReasonSource(string source) =>
        source.Contains(AddIncidentResolutionReason.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AddIncidentResolutionReason.DowngradeBlockedMessage, StringComparison.Ordinal) &&
        source.Contains("ALTER TABLE incidents.incidents", StringComparison.Ordinal) &&
        source.Split("DROP COLUMN", StringSplitOptions.None).Length - 1 == 2 &&
        source.Contains("DROP COLUMN resolution_reason_pii_key_version,", StringComparison.Ordinal) &&
        source.Contains("DROP COLUMN resolution_reason_ciphertext;", StringComparison.Ordinal) &&
        source.Split("DROP CONSTRAINT", StringSplitOptions.None).Length - 1 == 2 &&
        source.Contains("DROP CONSTRAINT incidents_resolution_reason_downgrade_guard,", StringComparison.Ordinal) &&
        source.Contains("DROP CONSTRAINT incidents_resolution_reason_check,", StringComparison.Ordinal) &&
        !source.Contains("drop column", StringComparison.Ordinal) &&
        !source.Contains("drop constraint", StringComparison.Ordinal) &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP TRIGGER", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ROW LEVEL SECURITY;", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE incidents", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT ", StringComparison.Ordinal) &&
        !source.Contains("REVOKE ", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>INC-FAILED-ATTEMPT-DISPATCH-DECIDES-2026-10-11: one nullability change on incidents.incidents and a
    /// rollback that restores NOT NULL or refuses while any incident leaves its next action to dispatch; no row,
    /// grant, policy, trigger, check or other object is added, dropped or rewritten.</summary>
    private static bool IsIncidentDispatchDecisionSource(string source) =>
        source.Contains(AllowDispatchDecidedNextAction.DecisionId, StringComparison.Ordinal) &&
        source.Contains(AllowDispatchDecidedNextAction.DowngradeBlocked, StringComparison.Ordinal) &&
        source.Contains("ALTER TABLE incidents.incidents ALTER COLUMN next_action DROP NOT NULL;", StringComparison.Ordinal) &&
        source.Contains("ALTER TABLE incidents.incidents ALTER COLUMN next_action SET NOT NULL;", StringComparison.Ordinal) &&
        source.Split("ALTER TABLE", StringSplitOptions.None).Length - 1 == 2 &&
        source.Split("DROP ", StringSplitOptions.None).Length - 1 == 1 &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP COLUMN", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP CONSTRAINT", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP INDEX", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP POLICY", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP FUNCTION", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DROP TRIGGER", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("ROW LEVEL SECURITY;", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("INSERT INTO", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("UPDATE incidents", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("GRANT ", StringComparison.Ordinal) &&
        !source.Contains("REVOKE ", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>The INC-001 evidence index step: it only adds incident_evidence_order_proof_idx, and its rollback
    /// drops exactly that index.</summary>
    private static bool IsIncidentEvidenceIndexSource(string source) =>
        source.Contains("CREATE INDEX IF NOT EXISTS incident_evidence_order_proof_idx", StringComparison.Ordinal) &&
        source.Contains("DROP INDEX IF EXISTS incidents.incident_evidence_order_proof_idx;", StringComparison.Ordinal) &&
        source.Split("DROP ", StringSplitOptions.None).Length - 1 == 1 &&
        !source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("DELETE FROM", StringComparison.OrdinalIgnoreCase) &&
        !source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) &&
        !source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal);

    /// <summary>An earlier Incidents lane migration that must keep its reviewed shape.</summary>
    private static void VerifyIncidentsSource(string root, string migrationId, string sourcePath, Func<string, bool> isValid)
    {
        var path = Path.Combine(root, sourcePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            throw new BaselineVerificationException("Incidents evolution migration is missing.");
        }

        var source = File.ReadAllText(path);
        if (!source.Contains(migrationId, StringComparison.Ordinal) || !isValid(source))
        {
            throw new BaselineVerificationException(
                "Incidents evolution migration is destructive or has an unexpected identifier.");
        }
    }

    /// <summary>An earlier Organizations lane migration that must keep its reviewed shape.</summary>
    private static void VerifyOrganizationsSource(string root, string migrationId, string sourcePath, Func<string, bool> isValid)
    {
        var path = Path.Combine(root, sourcePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            throw new BaselineVerificationException("Organizations evolution migration is missing.");
        }

        var source = File.ReadAllText(path);
        if (!source.Contains(migrationId, StringComparison.Ordinal) || !isValid(source))
        {
            throw new BaselineVerificationException(
                "Organizations evolution migration is destructive or has an unexpected identifier.");
        }
    }

    /// <summary>An earlier lane migration that must keep its fail-closed rollback and stay non-destructive.</summary>
    private static void VerifyFailClosedSource(
        string root,
        string module,
        string migrationId,
        string sourcePath,
        string downgradeToken)
    {
        var path = Path.Combine(root, sourcePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            throw new BaselineVerificationException($"{module} evolution migration is missing.");
        }

        var source = File.ReadAllText(path);
        if (!source.Contains(migrationId, StringComparison.Ordinal) ||
            !source.Contains(downgradeToken, StringComparison.Ordinal) ||
            source.Contains("DROP TABLE", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("DROP ROLE", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("TRUNCATE", StringComparison.OrdinalIgnoreCase) ||
            source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) ||
            source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) ||
            source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal))
        {
            throw new BaselineVerificationException(
                $"{module} evolution migration is destructive or has an unexpected identifier.");
        }
    }

    private static void VerifyAdoptionSource(
        string root,
        string module,
        string migrationId,
        string sourcePath)
    {
        var path = Path.Combine(root, sourcePath.Replace('/', Path.DirectorySeparatorChar));
        if (!File.Exists(path))
        {
            throw new BaselineVerificationException($"{module} adoption migration is missing.");
        }

        var source = File.ReadAllText(path);
        if (!source.Contains(migrationId, StringComparison.Ordinal) ||
            source.Contains("migrationBuilder.CreateTable", StringComparison.Ordinal) ||
            source.Contains("migrationBuilder.Alter", StringComparison.Ordinal) ||
            source.Contains("migrationBuilder.DropTable", StringComparison.Ordinal))
        {
            throw new BaselineVerificationException(
                $"{module} adoption migration is destructive or has an unexpected identifier.");
        }
    }

    private static async Task MigrateIdentityAsync(string connectionString, CancellationToken cancellationToken,
        bool azureOwnershipBridge)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        var options = new DbContextOptionsBuilder<IdentityDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(IdentityDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_identity", "platform");
            })
            .Options;
        if (!azureOwnershipBridge)
        {
            await using (var context = new IdentityDbContext(options, new TenantDatabaseExecutionState()))
            {
                await context.Database.MigrateAsync(cancellationToken);
            }

            await using var verification = await connection.BeginTransactionAsync(cancellationToken);
            await DatabaseBaselineAssertions.AssertSessionExecutorInstalledAsync(
                connection, verification, cancellationToken);
            await verification.RollbackAsync(cancellationToken);
            return;
        }

        // E-002/BFF-SESSION-TABLE-SHAPE: transferring the five session functions to the session executor as
        // a non-superuser needs SET on the executor and a transaction-scoped CREATE on schema security,
        // exactly like the Custody OPS-003 bridge; nothing else is granted and nothing survives the commit.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var stage = "lock";
        try
        {
            await using (var advisory = new NpgsqlCommand(
                "SELECT pg_catalog.pg_advisory_xact_lock(@key)", connection, transaction))
            {
                advisory.Parameters.AddWithValue("key", CanonicalBaselineContract.AdvisoryLockKey);
                await advisory.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "capability-gate";
            await using (var capability = new NpgsqlCommand("""
                SELECT pg_catalog.to_regrole('paqueteria_session_executor') IS NOT NULL
                   AND pg_catalog.pg_has_role(session_user,'paqueteria_session_executor','SET')
                """, connection, transaction))
            {
                if (await capability.ExecuteScalarAsync(cancellationToken) is not true)
                {
                    throw new InvalidOperationException(
                        "E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles=paqueteria_session_executor; STOP_FOR_CONTRACT_REVIEW");
                }
            }

            stage = "create-prestate";
            await using (var prestate = new NpgsqlCommand(
                "SELECT pg_catalog.has_schema_privilege('paqueteria_session_executor','security','CREATE')",
                connection, transaction))
            {
                if (await prestate.ExecuteScalarAsync(cancellationToken) is true)
                {
                    throw new InvalidOperationException(
                        "E002_CREATE_PRESTATE_PRESENT role=paqueteria_session_executor schema=security; STOP_FOR_CONTRACT_REVIEW");
                }
            }

            stage = "grant-temporary-create";
            await using (var grant = new NpgsqlCommand(
                "GRANT CREATE ON SCHEMA security TO paqueteria_session_executor", connection, transaction))
            {
                await grant.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "bff-session-ef-migration";
            await using (var context = new IdentityDbContext(options, new TenantDatabaseExecutionState()))
            {
                await using (var historyExists = new NpgsqlCommand(
                    "SELECT to_regclass('platform.__ef_migrations_history_identity') IS NOT NULL",
                    connection, transaction))
                {
                    if (await historyExists.ExecuteScalarAsync(cancellationToken) is not true)
                    {
                        var createHistory = context.GetService<IHistoryRepository>().GetCreateScript();
                        await using var create = new NpgsqlCommand(createHistory, connection, transaction);
                        await create.ExecuteNonQueryAsync(cancellationToken);
                    }
                }

                await context.Database.UseTransactionAsync(transaction, cancellationToken);
                await context.Database.MigrateAsync(cancellationToken);
            }

            // Revoke as the schema owner that granted it, whatever role the migration left active.
            stage = "revoke-temporary-create";
            await using (var revoke = new NpgsqlCommand("""
                SET LOCAL ROLE paqueteria_migrator;
                REVOKE CREATE ON SCHEMA security FROM paqueteria_session_executor;
                RESET ROLE;
                """, connection, transaction))
            {
                await revoke.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "assert-session-boundary";
            await DatabaseBaselineAssertions.AssertSessionExecutorInstalledAsync(
                connection, transaction, cancellationToken);
            stage = "commit";
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception)
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw new InvalidOperationException(
                $"E002_IDENTITY_BRIDGE_FAILED stage={stage} SQLSTATE={exception.SqlState} message={exception.MessageText}; " +
                "STOP_FOR_CONTRACT_REVIEW",
                exception);
        }
        catch
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
    }

    /// <summary>
    /// The privileged roles the Organizations lane hands a function to: REG-001/REG-002 and RETENTION-DELETIONS-2026-12-26
    /// (AI-08 OPS-006). On a populated Azure installation that predates the retention executor, an administrator creates
    /// it (NOLOGIN BYPASSRLS) with SET for the deployment role first; until then the bridge stops before writing anything.
    /// </summary>
    private static readonly string[] OrganizationsLaneExecutors =
        ["paqueteria_registration_executor", "paqueteria_retention_executor"];

    private static async Task MigrateOrganizationsAsync(string connectionString, CancellationToken cancellationToken,
        bool azureOwnershipBridge)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        var options = new DbContextOptionsBuilder<OrganizationsDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(OrganizationsDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_organizations", "platform");
            })
            .Options;
        if (!azureOwnershipBridge)
        {
            await using (var context = new OrganizationsDbContext(options, new TenantDatabaseExecutionState()))
            {
                await context.Database.MigrateAsync(cancellationToken);
            }

            await using var verification = await connection.BeginTransactionAsync(cancellationToken);
            await DatabaseBaselineAssertions.AssertRegistrationExecutorInstalledAsync(
                connection, verification, cancellationToken);
            await DatabaseBaselineAssertions.AssertRetentionExecutorInstalledAsync(
                connection, verification, cancellationToken);
            await verification.RollbackAsync(cancellationToken);
            return;
        }

        // E-002/REG-001/REG-002: transferring the nine registration functions to the registration executor as a
        // non-superuser needs SET on the executor and a transaction-scoped CREATE on schema security,
        // exactly like the Custody OPS-003 bridge; nothing else is granted and nothing survives the commit.
        // RETENTION-DELETIONS-2026-12-26: the same lane hands security.list_retention_organizations(uuid,integer) to the
        // retention executor, so both executors pass the same gate and receive the same temporary CREATE.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var stage = "lock";
        try
        {
            await using (var advisory = new NpgsqlCommand(
                "SELECT pg_catalog.pg_advisory_xact_lock(@key)", connection, transaction))
            {
                advisory.Parameters.AddWithValue("key", CanonicalBaselineContract.AdvisoryLockKey);
                await advisory.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var executor in OrganizationsLaneExecutors)
            {
                stage = "capability-gate";
                await using (var capability = new NpgsqlCommand("""
                    SELECT pg_catalog.to_regrole(@role) IS NOT NULL
                       AND pg_catalog.pg_has_role(session_user,@role,'SET')
                    """, connection, transaction))
                {
                    capability.Parameters.AddWithValue("role", executor);
                    if (await capability.ExecuteScalarAsync(cancellationToken) is not true)
                    {
                        throw new InvalidOperationException(
                            $"E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles={executor}; STOP_FOR_CONTRACT_REVIEW");
                    }
                }

                stage = "create-prestate";
                await using (var prestate = new NpgsqlCommand(
                    "SELECT pg_catalog.has_schema_privilege(@role,'security','CREATE')",
                    connection, transaction))
                {
                    prestate.Parameters.AddWithValue("role", executor);
                    if (await prestate.ExecuteScalarAsync(cancellationToken) is true)
                    {
                        throw new InvalidOperationException(
                            $"E002_CREATE_PRESTATE_PRESENT role={executor} schema=security; STOP_FOR_CONTRACT_REVIEW");
                    }
                }
            }

            stage = "grant-temporary-create";
            await using (var grant = new NpgsqlCommand(
                "GRANT CREATE ON SCHEMA security TO paqueteria_registration_executor, paqueteria_retention_executor",
                connection, transaction))
            {
                await grant.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "organizations-lane-ef-migration";
            await using (var context = new OrganizationsDbContext(options, new TenantDatabaseExecutionState()))
            {
                await using (var historyExists = new NpgsqlCommand(
                    "SELECT to_regclass('platform.__ef_migrations_history_organizations') IS NOT NULL",
                    connection, transaction))
                {
                    if (await historyExists.ExecuteScalarAsync(cancellationToken) is not true)
                    {
                        var createHistory = context.GetService<IHistoryRepository>().GetCreateScript();
                        await using var create = new NpgsqlCommand(createHistory, connection, transaction);
                        await create.ExecuteNonQueryAsync(cancellationToken);
                    }
                }

                await context.Database.UseTransactionAsync(transaction, cancellationToken);
                await context.Database.MigrateAsync(cancellationToken);
            }

            // Revoke as the schema owner that granted it, whatever role the migration left active.
            stage = "revoke-temporary-create";
            await using (var revoke = new NpgsqlCommand("""
                SET LOCAL ROLE paqueteria_migrator;
                REVOKE CREATE ON SCHEMA security FROM paqueteria_registration_executor, paqueteria_retention_executor;
                RESET ROLE;
                """, connection, transaction))
            {
                await revoke.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "assert-registration-boundary";
            await DatabaseBaselineAssertions.AssertRegistrationExecutorInstalledAsync(
                connection, transaction, cancellationToken);
            stage = "assert-retention-boundary";
            await DatabaseBaselineAssertions.AssertRetentionExecutorInstalledAsync(
                connection, transaction, cancellationToken);
            stage = "commit";
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception)
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw new InvalidOperationException(
                $"E002_ORGANIZATIONS_BRIDGE_FAILED stage={stage} SQLSTATE={exception.SqlState} message={exception.MessageText}; " +
                "STOP_FOR_CONTRACT_REVIEW",
                exception);
        }
        catch
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
    }

    private static async Task MigrateLocationsAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        var options = new DbContextOptionsBuilder<LocationsDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.UseNetTopologySuite();
                postgres.MigrationsAssembly(typeof(LocationsDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_locations", "platform");
            })
            .Options;
        await using var context = new LocationsDbContext(options, new TenantDatabaseExecutionState());
        await context.Database.MigrateAsync(cancellationToken);
    }

    private static async Task MigratePricingAsync(string connectionString, CancellationToken cancellationToken,
        bool azureOwnershipBridge)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        var options = new DbContextOptionsBuilder<PricingDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(PricingDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_pricing", "platform");
            })
            .Options;
        if (!azureOwnershipBridge)
        {
            await using (var context = new PricingDbContext(options, new TenantDatabaseExecutionState()))
            {
                await context.Database.MigrateAsync(cancellationToken);
            }

            await using var verification = await connection.BeginTransactionAsync(cancellationToken);
            await DatabaseBaselineAssertions.AssertMasterDataLoaderInstalledAsync(
                connection, verification, cancellationToken);
            await verification.RollbackAsync(cancellationToken);
            return;
        }

        // E-002/MDM-001-OPERATOR-LOADER: transferring the loader function to the master data executor as a
        // non-superuser needs SET on the executor and a transaction-scoped CREATE on schema security, exactly
        // like the Organizations REG-001 bridge; nothing else is granted and nothing survives the commit.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var stage = "lock";
        try
        {
            await using (var advisory = new NpgsqlCommand(
                "SELECT pg_catalog.pg_advisory_xact_lock(@key)", connection, transaction))
            {
                advisory.Parameters.AddWithValue("key", CanonicalBaselineContract.AdvisoryLockKey);
                await advisory.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "capability-gate";
            await using (var capability = new NpgsqlCommand("""
                SELECT pg_catalog.to_regrole('paqueteria_master_data_executor') IS NOT NULL
                   AND pg_catalog.to_regrole('paqueteria_master_data_loader') IS NOT NULL
                   AND pg_catalog.pg_has_role(session_user,'paqueteria_master_data_executor','SET')
                """, connection, transaction))
            {
                if (await capability.ExecuteScalarAsync(cancellationToken) is not true)
                {
                    throw new InvalidOperationException(
                        "E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles=paqueteria_master_data_executor,paqueteria_master_data_loader; STOP_FOR_CONTRACT_REVIEW");
                }
            }

            stage = "create-prestate";
            await using (var prestate = new NpgsqlCommand(
                "SELECT pg_catalog.has_schema_privilege('paqueteria_master_data_executor','security','CREATE')",
                connection, transaction))
            {
                if (await prestate.ExecuteScalarAsync(cancellationToken) is true)
                {
                    throw new InvalidOperationException(
                        "E002_CREATE_PRESTATE_PRESENT role=paqueteria_master_data_executor schema=security; STOP_FOR_CONTRACT_REVIEW");
                }
            }

            stage = "grant-temporary-create";
            await using (var grant = new NpgsqlCommand(
                "GRANT CREATE ON SCHEMA security TO paqueteria_master_data_executor", connection, transaction))
            {
                await grant.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "mdm001-ef-migration";
            await using (var context = new PricingDbContext(options, new TenantDatabaseExecutionState()))
            {
                await using (var historyExists = new NpgsqlCommand(
                    "SELECT to_regclass('platform.__ef_migrations_history_pricing') IS NOT NULL",
                    connection, transaction))
                {
                    if (await historyExists.ExecuteScalarAsync(cancellationToken) is not true)
                    {
                        var createHistory = context.GetService<IHistoryRepository>().GetCreateScript();
                        await using var create = new NpgsqlCommand(createHistory, connection, transaction);
                        await create.ExecuteNonQueryAsync(cancellationToken);
                    }
                }

                await context.Database.UseTransactionAsync(transaction, cancellationToken);
                await context.Database.MigrateAsync(cancellationToken);
            }

            // Revoke as the schema owner that granted it, whatever role the migration left active.
            stage = "revoke-temporary-create";
            await using (var revoke = new NpgsqlCommand("""
                SET LOCAL ROLE paqueteria_migrator;
                REVOKE CREATE ON SCHEMA security FROM paqueteria_master_data_executor;
                RESET ROLE;
                """, connection, transaction))
            {
                await revoke.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "assert-master-data-boundary";
            await DatabaseBaselineAssertions.AssertMasterDataLoaderInstalledAsync(
                connection, transaction, cancellationToken);
            stage = "commit";
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception)
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw new InvalidOperationException(
                $"E002_PRICING_BRIDGE_FAILED stage={stage} SQLSTATE={exception.SqlState} message={exception.MessageText}; " +
                "STOP_FOR_CONTRACT_REVIEW",
                exception);
        }
        catch
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
    }

    private static async Task MigrateDriversAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        var options = new DbContextOptionsBuilder<DriversDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.UseNetTopologySuite();
                postgres.MigrationsAssembly(typeof(DriversDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_drivers", "platform");
            })
            .Options;
        await using var context = new DriversDbContext(options, new TenantDatabaseExecutionState());
        await context.Database.MigrateAsync(cancellationToken);
    }

    /// <summary>
    /// The privileged roles the Orders lane hands a function to: ADR-034 (LIF-001) and ORD-AUTO-CLOSE-2026-10-10. On a
    /// populated Azure installation that predates either one, an administrator creates it (NOLOGIN BYPASSRLS) with SET
    /// for the deployment role first; until then the bridge stops before writing anything.
    /// </summary>
    private static readonly string[] OrdersLaneExecutors =
        ["paqueteria_lifecycle_executor", "paqueteria_auto_close_executor"];

    private static async Task MigrateOrdersAsync(string connectionString, CancellationToken cancellationToken,
        bool azureOwnershipBridge)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        var options = new DbContextOptionsBuilder<OrdersDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(OrdersDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_orders", "platform");
            })
            .Options;
        if (!azureOwnershipBridge)
        {
            await using (var context = new OrdersDbContext(options, new TenantDatabaseExecutionState()))
            {
                await context.Database.MigrateAsync(cancellationToken);
            }

            await using var verification = await connection.BeginTransactionAsync(cancellationToken);
            await DatabaseBaselineAssertions.AssertLifecycleExecutorInstalledAsync(
                connection, verification, cancellationToken);
            await DatabaseBaselineAssertions.AssertAutoCloseExecutorInstalledAsync(
                connection, verification, cancellationToken);
            await verification.RollbackAsync(cancellationToken);
            return;
        }

        // E-002/ADR-034: transferring security.finalize_expired_orders(integer) to the lifecycle executor
        // as a non-superuser needs SET on the executor and a transaction-scoped CREATE on schema security,
        // exactly like the Notifications bridge; nothing else is granted and nothing survives the commit.
        // ORD-AUTO-CLOSE-2026-10-10: the same lane hands security.list_auto_close_owner_organizations(uuid,integer)
        // to the auto-close executor, so both executors pass the same gate and receive the same temporary CREATE.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var stage = "lock";
        try
        {
            await using (var advisory = new NpgsqlCommand(
                "SELECT pg_catalog.pg_advisory_xact_lock(@key)", connection, transaction))
            {
                advisory.Parameters.AddWithValue("key", CanonicalBaselineContract.AdvisoryLockKey);
                await advisory.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var executor in OrdersLaneExecutors)
            {
                stage = "capability-gate";
                await using (var capability = new NpgsqlCommand("""
                    SELECT pg_catalog.to_regrole(@role) IS NOT NULL
                       AND pg_catalog.pg_has_role(session_user,@role,'SET')
                    """, connection, transaction))
                {
                    capability.Parameters.AddWithValue("role", executor);
                    if (await capability.ExecuteScalarAsync(cancellationToken) is not true)
                    {
                        throw new InvalidOperationException(
                            $"E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles={executor}; STOP_FOR_CONTRACT_REVIEW");
                    }
                }

                stage = "create-prestate";
                await using (var prestate = new NpgsqlCommand(
                    "SELECT pg_catalog.has_schema_privilege(@role,'security','CREATE')",
                    connection, transaction))
                {
                    prestate.Parameters.AddWithValue("role", executor);
                    if (await prestate.ExecuteScalarAsync(cancellationToken) is true)
                    {
                        throw new InvalidOperationException(
                            $"E002_CREATE_PRESTATE_PRESENT role={executor} schema=security; STOP_FOR_CONTRACT_REVIEW");
                    }
                }
            }

            stage = "grant-temporary-create";
            await using (var grant = new NpgsqlCommand(
                "GRANT CREATE ON SCHEMA security TO paqueteria_lifecycle_executor, paqueteria_auto_close_executor",
                connection, transaction))
            {
                await grant.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "orders-lane-ef-migration";
            await using (var context = new OrdersDbContext(options, new TenantDatabaseExecutionState()))
            {
                await using (var historyExists = new NpgsqlCommand(
                    "SELECT to_regclass('platform.__ef_migrations_history_orders') IS NOT NULL",
                    connection, transaction))
                {
                    if (await historyExists.ExecuteScalarAsync(cancellationToken) is not true)
                    {
                        var createHistory = context.GetService<IHistoryRepository>().GetCreateScript();
                        await using var create = new NpgsqlCommand(createHistory, connection, transaction);
                        await create.ExecuteNonQueryAsync(cancellationToken);
                    }
                }

                await context.Database.UseTransactionAsync(transaction, cancellationToken);
                await context.Database.MigrateAsync(cancellationToken);
            }

            // Revoke as the schema owner that granted it, whatever role the migration left active.
            stage = "revoke-temporary-create";
            await using (var revoke = new NpgsqlCommand("""
                SET LOCAL ROLE paqueteria_migrator;
                REVOKE CREATE ON SCHEMA security FROM paqueteria_lifecycle_executor, paqueteria_auto_close_executor;
                RESET ROLE;
                """, connection, transaction))
            {
                await revoke.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "assert-lifecycle-boundary";
            await DatabaseBaselineAssertions.AssertLifecycleExecutorInstalledAsync(
                connection, transaction, cancellationToken);
            stage = "assert-auto-close-boundary";
            await DatabaseBaselineAssertions.AssertAutoCloseExecutorInstalledAsync(
                connection, transaction, cancellationToken);
            stage = "commit";
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception)
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw new InvalidOperationException(
                $"E002_ORDERS_BRIDGE_FAILED stage={stage} SQLSTATE={exception.SqlState} message={exception.MessageText}; " +
                "STOP_FOR_CONTRACT_REVIEW",
                exception);
        }
        catch
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
    }

    private static async Task MigrateDispatchAsync(string connectionString, CancellationToken cancellationToken,
        bool azureOwnershipBridge)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        var options = new DbContextOptionsBuilder<DispatchDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(DispatchDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_dispatch", "platform");
            })
            .Options;
        if (!azureOwnershipBridge)
        {
            await using (var context = new DispatchDbContext(options, new TenantDatabaseExecutionState()))
            {
                await context.Database.MigrateAsync(cancellationToken);
            }

            await using var verification = await connection.BeginTransactionAsync(cancellationToken);
            await DatabaseBaselineAssertions.AssertOperatorOutboxExecutorInstalledAsync(
                connection, verification, cancellationToken);
            await verification.RollbackAsync(cancellationToken);
            return;
        }

        // E-002/DSP-OPERATOR-OWNER-OUTBOX-DEFINER-2026-10-03: transferring the two operator outbox functions to
        // the operator outbox executor as a non-superuser needs SET on the executor and a transaction-scoped
        // CREATE on schema security, exactly like the Orders LIF-001 bridge; nothing else is granted and nothing
        // survives the commit.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var stage = "lock";
        try
        {
            await using (var advisory = new NpgsqlCommand(
                "SELECT pg_catalog.pg_advisory_xact_lock(@key)", connection, transaction))
            {
                advisory.Parameters.AddWithValue("key", CanonicalBaselineContract.AdvisoryLockKey);
                await advisory.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "capability-gate";
            await using (var capability = new NpgsqlCommand("""
                SELECT pg_catalog.to_regrole('paqueteria_operator_outbox_executor') IS NOT NULL
                   AND pg_catalog.pg_has_role(session_user,'paqueteria_operator_outbox_executor','SET')
                """, connection, transaction))
            {
                if (await capability.ExecuteScalarAsync(cancellationToken) is not true)
                {
                    throw new InvalidOperationException(
                        "E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles=paqueteria_operator_outbox_executor; STOP_FOR_CONTRACT_REVIEW");
                }
            }

            stage = "create-prestate";
            await using (var prestate = new NpgsqlCommand(
                "SELECT pg_catalog.has_schema_privilege('paqueteria_operator_outbox_executor','security','CREATE')",
                connection, transaction))
            {
                if (await prestate.ExecuteScalarAsync(cancellationToken) is true)
                {
                    throw new InvalidOperationException(
                        "E002_CREATE_PRESTATE_PRESENT role=paqueteria_operator_outbox_executor schema=security; STOP_FOR_CONTRACT_REVIEW");
                }
            }

            stage = "grant-temporary-create";
            await using (var grant = new NpgsqlCommand(
                "GRANT CREATE ON SCHEMA security TO paqueteria_operator_outbox_executor", connection, transaction))
            {
                await grant.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "dsp-operator-outbox-ef-migration";
            await using (var context = new DispatchDbContext(options, new TenantDatabaseExecutionState()))
            {
                await using (var historyExists = new NpgsqlCommand(
                    "SELECT to_regclass('platform.__ef_migrations_history_dispatch') IS NOT NULL",
                    connection, transaction))
                {
                    if (await historyExists.ExecuteScalarAsync(cancellationToken) is not true)
                    {
                        var createHistory = context.GetService<IHistoryRepository>().GetCreateScript();
                        await using var create = new NpgsqlCommand(createHistory, connection, transaction);
                        await create.ExecuteNonQueryAsync(cancellationToken);
                    }
                }

                await context.Database.UseTransactionAsync(transaction, cancellationToken);
                await context.Database.MigrateAsync(cancellationToken);
            }

            // Revoke as the schema owner that granted it, whatever role the migration left active.
            stage = "revoke-temporary-create";
            await using (var revoke = new NpgsqlCommand("""
                SET LOCAL ROLE paqueteria_migrator;
                REVOKE CREATE ON SCHEMA security FROM paqueteria_operator_outbox_executor;
                RESET ROLE;
                """, connection, transaction))
            {
                await revoke.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "assert-operator-outbox-boundary";
            await DatabaseBaselineAssertions.AssertOperatorOutboxExecutorInstalledAsync(
                connection, transaction, cancellationToken);
            stage = "commit";
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception)
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw new InvalidOperationException(
                $"E002_DISPATCH_BRIDGE_FAILED stage={stage} SQLSTATE={exception.SqlState} message={exception.MessageText}; " +
                "STOP_FOR_CONTRACT_REVIEW",
                exception);
        }
        catch
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
    }

    private static async Task MigrateCustodyAsync(string connectionString, CancellationToken cancellationToken,
        bool azureOwnershipBridge)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        var options = new DbContextOptionsBuilder<CustodyDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.UseNetTopologySuite();
                postgres.MigrationsAssembly(typeof(CustodyDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_custody", "platform");
            })
            .Options;
        if (!azureOwnershipBridge)
        {
            await using (var context = new CustodyDbContext(options, new TenantDatabaseExecutionState()))
            {
                await context.Database.MigrateAsync(cancellationToken);
            }

            await using var verification = await connection.BeginTransactionAsync(cancellationToken);
            await DatabaseBaselineAssertions.AssertCleanupExecutorInstalledAsync(
                connection, verification, cancellationToken);
            await verification.RollbackAsync(cancellationToken);
            return;
        }

        // E-002/OPS-003-CLEANUP-ROLE: transferring the two cleanup functions to the cleanup executor as a
        // non-superuser needs SET on the executor and a transaction-scoped CREATE on schema security,
        // exactly like the Orders LIF-001 bridge; nothing else is granted and nothing survives the commit.
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var stage = "lock";
        try
        {
            await using (var advisory = new NpgsqlCommand(
                "SELECT pg_catalog.pg_advisory_xact_lock(@key)", connection, transaction))
            {
                advisory.Parameters.AddWithValue("key", CanonicalBaselineContract.AdvisoryLockKey);
                await advisory.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "capability-gate";
            await using (var capability = new NpgsqlCommand("""
                SELECT pg_catalog.to_regrole('paqueteria_cleanup_executor') IS NOT NULL
                   AND pg_catalog.pg_has_role(session_user,'paqueteria_cleanup_executor','SET')
                """, connection, transaction))
            {
                if (await capability.ExecuteScalarAsync(cancellationToken) is not true)
                {
                    throw new InvalidOperationException(
                        "E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles=paqueteria_cleanup_executor; STOP_FOR_CONTRACT_REVIEW");
                }
            }

            stage = "create-prestate";
            await using (var prestate = new NpgsqlCommand(
                "SELECT pg_catalog.has_schema_privilege('paqueteria_cleanup_executor','security','CREATE')",
                connection, transaction))
            {
                if (await prestate.ExecuteScalarAsync(cancellationToken) is true)
                {
                    throw new InvalidOperationException(
                        "E002_CREATE_PRESTATE_PRESENT role=paqueteria_cleanup_executor schema=security; STOP_FOR_CONTRACT_REVIEW");
                }
            }

            stage = "grant-temporary-create";
            await using (var grant = new NpgsqlCommand(
                "GRANT CREATE ON SCHEMA security TO paqueteria_cleanup_executor", connection, transaction))
            {
                await grant.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "ops003-ef-migration";
            await using (var context = new CustodyDbContext(options, new TenantDatabaseExecutionState()))
            {
                await using (var historyExists = new NpgsqlCommand(
                    "SELECT to_regclass('platform.__ef_migrations_history_custody') IS NOT NULL",
                    connection, transaction))
                {
                    if (await historyExists.ExecuteScalarAsync(cancellationToken) is not true)
                    {
                        var createHistory = context.GetService<IHistoryRepository>().GetCreateScript();
                        await using var create = new NpgsqlCommand(createHistory, connection, transaction);
                        await create.ExecuteNonQueryAsync(cancellationToken);
                    }
                }

                await context.Database.UseTransactionAsync(transaction, cancellationToken);
                await context.Database.MigrateAsync(cancellationToken);
            }

            // Revoke as the schema owner that granted it, whatever role the migration left active.
            stage = "revoke-temporary-create";
            await using (var revoke = new NpgsqlCommand("""
                SET LOCAL ROLE paqueteria_migrator;
                REVOKE CREATE ON SCHEMA security FROM paqueteria_cleanup_executor;
                RESET ROLE;
                """, connection, transaction))
            {
                await revoke.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "assert-cleanup-boundary";
            await DatabaseBaselineAssertions.AssertCleanupExecutorInstalledAsync(
                connection, transaction, cancellationToken);
            stage = "commit";
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception)
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw new InvalidOperationException(
                $"E002_CUSTODY_BRIDGE_FAILED stage={stage} SQLSTATE={exception.SqlState} message={exception.MessageText}; " +
                "STOP_FOR_CONTRACT_REVIEW",
                exception);
        }
        catch
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw;
        }
    }

    private static async Task MigrateIncidentsAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        var options = new DbContextOptionsBuilder<IncidentsDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(IncidentsDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_incidents", "platform");
            })
            .Options;
        await using var context = new IncidentsDbContext(options, new TenantDatabaseExecutionState());
        await context.Database.MigrateAsync(cancellationToken);
    }

    private static async Task MigrateFinanceAsync(string connectionString, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(FinanceDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_finance", "platform");
            })
            .Options;
        await using var context = new FinanceDbContext(options, new TenantDatabaseExecutionState());
        await context.Database.MigrateAsync(cancellationToken);
    }

    private static async Task MigrateNotificationsAsync(string connectionString, CancellationToken cancellationToken,
        bool azureOwnershipBridge)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        if (!azureOwnershipBridge)
        {
            await using var context = new NotificationsDbContext(NotificationsOptions(connection));
            await context.Database.MigrateAsync(cancellationToken);
            return;
        }

        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        var interceptor = new E002Ntf001HistoryInterceptor();
        var stage = "grant-temporary-create";
        try
        {
            stage = "lock-and-reconfirm-notifications-pending";
            await using (var advisory = new NpgsqlCommand(
                "SELECT pg_catalog.pg_advisory_xact_lock(@key)", connection, transaction))
            {
                advisory.Parameters.AddWithValue("key", CanonicalBaselineContract.AdvisoryLockKey);
                await advisory.ExecuteNonQueryAsync(cancellationToken);
            }

            if (await E002NotificationStateReader.ReadAsync(connection, transaction, cancellationToken) !=
                E002NotificationState.Pending)
            {
                throw new InvalidOperationException(
                    "E002_ROUTINE_MAP_STATE_UNRESOLVED; Notifications changed before migration; STOP_FOR_CONTRACT_REVIEW");
            }

            // NTF-RECIPIENT-NOTICE-RECEIPTS-2026-10-25: the lane step 20261029000100_AddRecipientNoticeReceipts creates
            // its five functions as the receipt executor (AI-18), so the deployment principal needs SET on it; an Azure
            // administrator creates the role before the bridge runs. Nothing is written before this check.
            stage = "capability-gate";
            await using (var capability = new NpgsqlCommand("""
                SELECT pg_catalog.to_regrole(@role) IS NOT NULL
                   AND pg_catalog.pg_has_role(session_user,@role,'SET')
                """, connection, transaction))
            {
                capability.Parameters.AddWithValue("role", AddRecipientNoticeReceipts.Role);
                if (await capability.ExecuteScalarAsync(cancellationToken) is not true)
                {
                    throw new InvalidOperationException(
                        $"E002_EFFECTIVE_ROLE_CAPABILITY_MISSING roles={AddRecipientNoticeReceipts.Role}; STOP_FOR_CONTRACT_REVIEW");
                }
            }

            stage = "grant-temporary-create";
            await using (var grant = new NpgsqlCommand("""
                GRANT CREATE ON SCHEMA security,notifications TO paqueteria_outbox_executor
                """, connection, transaction))
            {
                await grant.ExecuteNonQueryAsync(cancellationToken);
            }

            var options = new DbContextOptionsBuilder<NotificationsDbContext>()
                .UseNpgsql(connection, postgres =>
                {
                    postgres.MigrationsAssembly(typeof(NotificationsDbContext).Assembly.FullName);
                    postgres.MigrationsHistoryTable("__ef_migrations_history_notifications", "platform");
                })
                .AddInterceptors(interceptor)
                .Options;
            await using (var context = new NotificationsDbContext(options))
            {
                await using (var historyExists = new NpgsqlCommand(
                    "SELECT to_regclass('platform.__ef_migrations_history_notifications') IS NOT NULL",
                    connection, transaction))
                {
                    if (await historyExists.ExecuteScalarAsync(cancellationToken) is not true)
                    {
                        var createHistory = context.GetService<IHistoryRepository>().GetCreateScript();
                        await using var create = new NpgsqlCommand(createHistory, connection, transaction);
                        await create.ExecuteNonQueryAsync(cancellationToken);
                    }
                }

                stage = "ntf001-ef-migration";
                await context.Database.UseTransactionAsync(transaction, cancellationToken);
                await context.Database.MigrateAsync(cancellationToken);
            }

            stage = "verify-transition-assertion";
            if (!interceptor.TargetAssertionExecuted)
            {
                throw new InvalidOperationException(
                    "E002_ROUTINE_MAP_TRANSITION_CONTEXT_INVALID; NTF-001 history interception missing; STOP_FOR_CONTRACT_REVIEW");
            }

            stage = "revoke-temporary-create";
            await using (var revoke = new NpgsqlCommand("""
                REVOKE CREATE ON SCHEMA security,notifications FROM paqueteria_outbox_executor
                """, connection, transaction))
            {
                await revoke.ExecuteNonQueryAsync(cancellationToken);
            }

            stage = "assert-target-applied";
            await new E002SemanticAssertions().AssertAsync(
                connection, E002NotificationState.Applied, transaction, cancellationToken);
            stage = "commit";
            await transaction.CommitAsync(cancellationToken);
        }
        catch (PostgresException exception)
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(CancellationToken.None);
            }

            throw new InvalidOperationException(
                $"E002_NTF_BRIDGE_FAILED stage={stage} SQLSTATE={exception.SqlState} message={exception.MessageText} " +
                $"first_sqlstate={interceptor.FirstPostgresFailure?.SqlState ?? exception.SqlState} " +
                $"first_message={interceptor.FirstPostgresFailure?.Message ?? exception.MessageText}; STOP_FOR_CONTRACT_REVIEW",
                exception);
        }
        catch
        {
            if (transaction.Connection is not null)
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            throw;
        }
    }

    private static async Task MigrateDataProtectionAsync(
        string connectionString,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        var options = new DbContextOptionsBuilder<PlatformDataProtectionDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(PlatformDataProtectionDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable(
                    PlatformDataProtectionSchema.MigrationsHistoryTable,
                    PlatformDataProtectionSchema.Schema);
            })
            .Options;
        await using var context = new PlatformDataProtectionDbContext(options);
        await context.Database.MigrateAsync(cancellationToken);
    }

    private static async Task MigratePlatformEvolutionAsync(
        string connectionString,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsMigratorAsync(connectionString, cancellationToken);
        await using var context = new PlatformEvolutionDbContext(PlatformEvolutionOptions(connection));
        await context.Database.MigrateAsync(cancellationToken);
    }

    internal static DbContextOptions<PlatformEvolutionDbContext> PlatformEvolutionOptions(NpgsqlConnection connection) =>
        new DbContextOptionsBuilder<PlatformEvolutionDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(PlatformEvolutionDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable(
                    PlatformEvolutionSchema.MigrationsHistoryTable,
                    PlatformEvolutionSchema.Schema);
            })
            .Options;

    private static DbContextOptions<NotificationsDbContext> NotificationsOptions(NpgsqlConnection connection)
    {
        var options = new DbContextOptionsBuilder<NotificationsDbContext>()
            .UseNpgsql(connection, postgres =>
            {
                postgres.MigrationsAssembly(typeof(NotificationsDbContext).Assembly.FullName);
                postgres.MigrationsHistoryTable("__ef_migrations_history_notifications", "platform");
            })
            .Options;
        return options;
    }

    private static async Task<NpgsqlConnection> OpenAsMigratorAsync(
        string connectionString,
        CancellationToken cancellationToken)
    {
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand("SET ROLE paqueteria_migrator;", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return connection;
    }
}
