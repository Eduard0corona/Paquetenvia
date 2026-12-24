using System.Data.Common;
using Dispatch.Application.Assignments;
using Drivers.Application.Eligibility;
using Npgsql;
using NpgsqlTypes;

namespace Dispatch.Infrastructure.Assignments;

public sealed class PostgreSqlDispatchAuthorizationReader : IDispatchAuthorizationReader
{
    public async Task<DispatchAuthorizationSnapshot> ReadAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid actorId,
        Guid organizationId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT u.status,m.role,m.status
            FROM identity.users u
            LEFT JOIN organizations.organization_memberships m
              ON m.user_id=u.id AND m.organization_id=@organization_id
            WHERE u.id=@actor_id
            ORDER BY CASE m.role WHEN 'PLATFORM_ADMIN' THEN 0 WHEN 'DISPATCHER' THEN 1 ELSE 2 END
            LIMIT 1
            """;
        await using var command = new NpgsqlCommand(sql, (NpgsqlConnection)connection, (NpgsqlTransaction)transaction);
        command.Parameters.Add(new NpgsqlParameter<Guid>("actor_id", NpgsqlDbType.Uuid)
        {
            TypedValue = actorId,
        });
        command.Parameters.Add(new NpgsqlParameter<Guid>("organization_id", NpgsqlDbType.Uuid)
        {
            TypedValue = organizationId,
        });
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return new(null, false, false);
        }

        return new(
            reader.IsDBNull(1) ? null : reader.GetString(1),
            reader.GetString(0) == "ACTIVE",
            !reader.IsDBNull(2) && reader.GetString(2) == "ACTIVE");
    }
}

public sealed class PostgreSqlAssignmentIdempotencyAccess : IAssignmentIdempotencyAccess
{
    public async Task AcquireLockAsync(
        DbConnection connection,
        DbTransaction transaction,
        CreateOwnDriverAssignmentCommand command,
        CancellationToken cancellationToken)
    {
        await using var query = new NpgsqlCommand(
            "SELECT pg_advisory_xact_lock(hashtextextended(@lock_key,0));",
            (NpgsqlConnection)connection,
            (NpgsqlTransaction)transaction);
        query.Parameters.Add(P(
            "lock_key",
            NpgsqlDbType.Text,
            $"{command.OrganizationId:D}:{PostgreSqlAssignmentToOrderCoordinator.IdempotencyScope}:{command.IdempotencyKey}"));
        await query.ExecuteNonQueryAsync(cancellationToken);
    }

    public async Task<AssignmentIdempotencyRecord?> FindAsync(
        DbConnection connection,
        DbTransaction transaction,
        CreateOwnDriverAssignmentCommand command,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT request_hash,response_status,response_body::text,resource_id
            FROM platform.idempotency_keys
            WHERE owner_org_id=@owner AND scope=@scope AND idempotency_key=@key
            """;
        await using var query = new NpgsqlCommand(
            sql,
            (NpgsqlConnection)connection,
            (NpgsqlTransaction)transaction);
        query.Parameters.Add(P("owner", NpgsqlDbType.Uuid, command.OrganizationId));
        query.Parameters.Add(P(
            "scope",
            NpgsqlDbType.Text,
            PostgreSqlAssignmentToOrderCoordinator.IdempotencyScope));
        query.Parameters.Add(P("key", NpgsqlDbType.Text, command.IdempotencyKey));
        await using var reader = await query.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        return new(
            reader.GetFieldValue<byte[]>(0),
            reader.IsDBNull(1) ? null : reader.GetInt32(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetGuid(3));
    }

    private static NpgsqlParameter P(string name, NpgsqlDbType type, object value) => new(name, type)
    {
        Value = value,
    };
}

public sealed class PostgreSqlAssignmentVisibilityDataReader(
    IDispatchDriverEligibilityReader eligibilityReader) : IAssignmentVisibilityDataReader
{
    public async Task<AssignmentOrderVisibilityData> ReadOrderAndPackagesAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid organizationId,
        Guid orderId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT id,owner_org_id,operator_org_id,city_id,service_area_id,status,version,public_id
            FROM orders.orders
            WHERE id=@order_id
              AND (owner_org_id=@organization_id OR operator_org_id=@organization_id)
            FOR UPDATE;

            SELECT package.weight_grams,package.dimensions_mm::text
            FROM orders.package_items package
            JOIN orders.orders visible_order ON visible_order.id=package.order_id
            WHERE package.order_id=@order_id
              AND (visible_order.owner_org_id=@organization_id
                   OR visible_order.operator_org_id=@organization_id)
            ORDER BY package.id;
            """;
        await using var command = new NpgsqlCommand(
            sql,
            (NpgsqlConnection)connection,
            (NpgsqlTransaction)transaction);
        command.Parameters.Add(P("order_id", NpgsqlDbType.Uuid, orderId));
        command.Parameters.Add(P("organization_id", NpgsqlDbType.Uuid, organizationId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        AssignmentVisibilityOrder? order = null;
        if (await reader.ReadAsync(cancellationToken))
        {
            order = new(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.IsDBNull(2) ? null : reader.GetGuid(2),
                reader.GetGuid(3),
                reader.IsDBNull(4) ? null : reader.GetGuid(4),
                reader.GetString(5),
                reader.GetInt32(6),
                reader.GetString(7));
        }

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw new AssignmentInfrastructureException(
                "Assignment visibility package result is missing.");
        }

        var packages = new List<AssignmentVisibilityPackage>();
        while (await reader.ReadAsync(cancellationToken))
        {
            packages.Add(new(reader.GetInt32(0), reader.GetString(1)));
        }

        return new(order, packages);
    }

    public Task<DriverEligibilitySnapshot?> ReadDriverProfileAndDocumentsAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid organizationId,
        Guid driverId,
        Guid cityId,
        Guid? serviceAreaId,
        CancellationToken cancellationToken) =>
        eligibilityReader.ReadAsync(
            connection,
            transaction,
            new EvaluateOwnDriverEligibilityCommand(
                Guid.Empty,
                organizationId,
                driverId,
                cityId,
                serviceAreaId,
                new DriverCapacityRequirement(0, 0, 0, []),
                DateTimeOffset.UnixEpoch),
            cancellationToken);

    private static NpgsqlParameter P(string name, NpgsqlDbType type, object? value) => new(name, type)
    {
        Value = value ?? DBNull.Value,
    };
}

public sealed class PostgreSqlDispatchDriverEligibilityReader : IDispatchDriverEligibilityReader
{
    public async Task<DriverEligibilitySnapshot?> ReadAsync(
        DbConnection connection,
        DbTransaction transaction,
        EvaluateOwnDriverEligibilityCommand eligibility,
        CancellationToken cancellationToken) =>
        await ReadAsync(
            connection,
            transaction,
            eligibility.DriverId,
            eligibility.OrganizationId,
            eligibility.CityId,
            eligibility.ServiceAreaId,
            cancellationToken);

    public async Task<DriverEligibilitySnapshot?> ReadAsync(
        DbConnection connection,
        DbTransaction transaction,
        EvaluateExternalDriverEligibilityCommand eligibility,
        CancellationToken cancellationToken) =>
        await ReadAsync(
            connection,
            transaction,
            eligibility.DriverId,
            eligibility.OrganizationId,
            eligibility.CityId,
            eligibility.ServiceAreaId,
            cancellationToken);

    public async Task<IReadOnlyList<DriverEligibilitySnapshot>> ReadExternalCandidatesAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid organizationId,
        Guid cityId,
        Guid? serviceAreaId,
        int limit,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        // One statement for the whole EXT-001 audience: candidate selection (active EXTERNAL
        // profile, active user, active DRIVER membership) plus the same profile, service-area
        // and latest-document projection that ReadAsync performs per driver.
        const string sql =
            """
            SELECT p.id,p.org_id,p.user_id,p.home_city_id,p.driver_type,p.vehicle_type,p.status,
                   u.status,
                   CASE WHEN @service_area_id IS NULL THEN NULL ELSE EXISTS (
                     SELECT 1
                     FROM drivers.driver_service_areas dsa
                     JOIN locations.service_areas sa ON sa.id=dsa.service_area_id
                     WHERE dsa.driver_id=p.id AND dsa.service_area_id=@service_area_id
                       AND dsa.org_id=p.org_id AND dsa.status='ACTIVE'
                       AND sa.owner_org_id=p.org_id AND sa.city_id=@city_id AND sa.status='ACTIVE'
                   ) END,
                   COALESCE(docs.types,ARRAY[]::text[]),
                   COALESCE(docs.statuses,ARRAY[]::text[]),
                   COALESCE(docs.object_keys,ARRAY[]::text[]),
                   COALESCE(docs.hashes,ARRAY[]::bytea[]),
                   COALESCE(docs.expirations,ARRAY[]::timestamptz[]),
                   o.driver_eligibility_policy_version,
                   COALESCE(docs.evidence_kinds,ARRAY[]::text[]),
                   o.organization_type
            FROM drivers.driver_profiles p
            JOIN identity.users u ON u.id=p.user_id AND u.status='ACTIVE'
            JOIN organizations.organizations o ON o.id=p.org_id
            LEFT JOIN LATERAL (
              SELECT array_agg(d.document_type ORDER BY d.document_type) AS types,
                     array_agg(d.status ORDER BY d.document_type) AS statuses,
                     array_agg(d.object_key ORDER BY d.document_type) AS object_keys,
                     array_agg(d.sha256 ORDER BY d.document_type) AS hashes,
                     array_agg(d.expires_at ORDER BY d.document_type) AS expirations,
                     array_agg(d.evidence_kind ORDER BY d.document_type) AS evidence_kinds
              FROM (
                SELECT DISTINCT ON (dd.document_type)
                       dd.document_type,dd.status,dd.object_key,dd.sha256,dd.expires_at,dd.evidence_kind
                FROM drivers.driver_documents dd
                WHERE dd.driver_id=p.id AND dd.org_id=p.org_id
                ORDER BY dd.document_type,dd.created_at DESC,dd.id DESC
              ) d
            ) docs ON true
            WHERE p.org_id=@organization_id AND p.driver_type='EXTERNAL' AND p.status='ACTIVE'
              AND EXISTS (
                SELECT 1
                FROM organizations.organization_memberships m
                WHERE m.user_id=p.user_id AND m.organization_id=p.org_id
                  AND m.role='DRIVER' AND m.status='ACTIVE')
            ORDER BY p.id
            LIMIT @limit
            """;
        await using var command = new NpgsqlCommand(
            sql,
            (NpgsqlConnection)connection,
            (NpgsqlTransaction)transaction);
        command.Parameters.Add(P("organization_id", NpgsqlDbType.Uuid, organizationId));
        command.Parameters.Add(P("service_area_id", NpgsqlDbType.Uuid, serviceAreaId));
        command.Parameters.Add(P("city_id", NpgsqlDbType.Uuid, cityId));
        command.Parameters.Add(P("limit", NpgsqlDbType.Integer, limit));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var snapshots = new List<DriverEligibilitySnapshot>();
        while (await reader.ReadAsync(cancellationToken))
        {
            var types = reader.GetFieldValue<string[]>(9);
            var statuses = reader.GetFieldValue<string[]>(10);
            // DRV-DOC-001-IN-PERSON-2026-11-02: an IN_PERSON document has no key and no hash (NULL elements).
            var objectKeys = reader.GetFieldValue<string?[]>(11);
            var hashes = reader.GetFieldValue<byte[]?[]>(12);
            var expirations = reader.GetFieldValue<DateTime?[]>(13);
            var evidenceKinds = reader.GetFieldValue<string[]>(15);
            if (statuses.Length != types.Length || objectKeys.Length != types.Length ||
                hashes.Length != types.Length || expirations.Length != types.Length ||
                evidenceKinds.Length != types.Length)
            {
                throw new AssignmentInfrastructureException(
                    "External driver candidate document projection is inconsistent.");
            }

            var documents = new Dictionary<string, DriverDocumentSnapshot>(StringComparer.Ordinal);
            for (var index = 0; index < types.Length; index++)
            {
                documents[types[index]] = new DriverDocumentSnapshot(
                    types[index],
                    statuses[index],
                    evidenceKinds[index],
                    objectKeys[index],
                    hashes[index],
                    expirations[index] is { } expiresAt
                        ? new DateTimeOffset(DateTime.SpecifyKind(expiresAt, DateTimeKind.Utc))
                        : null);
            }

            snapshots.Add(new DriverEligibilitySnapshot(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetGuid(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.GetString(7),
                true,
                reader.IsDBNull(8) ? null : reader.GetBoolean(8),
                documents,
                reader.GetString(14),
                reader.GetString(16)));
        }

        return snapshots;
    }

    private static async Task<DriverEligibilitySnapshot?> ReadAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid driverId,
        Guid organizationId,
        Guid cityId,
        Guid? serviceAreaId,
        CancellationToken cancellationToken)
    {
        const string sql =
            """
            SELECT p.id,p.org_id,p.user_id,p.home_city_id,p.driver_type,p.vehicle_type,p.status,
                   u.status,
                   EXISTS (
                     SELECT 1
                     FROM organizations.organization_memberships m
                     WHERE m.user_id=p.user_id AND m.organization_id=p.org_id
                       AND m.role='DRIVER' AND m.status='ACTIVE'
                   ),
                   CASE WHEN @service_area_id IS NULL THEN NULL ELSE EXISTS (
                     SELECT 1
                     FROM drivers.driver_service_areas dsa
                     JOIN locations.service_areas sa ON sa.id=dsa.service_area_id
                     WHERE dsa.driver_id=p.id AND dsa.service_area_id=@service_area_id
                       AND dsa.org_id=p.org_id AND dsa.status='ACTIVE'
                       AND sa.owner_org_id=p.org_id AND sa.city_id=@city_id AND sa.status='ACTIVE'
                   ) END,
                   o.driver_eligibility_policy_version,
                   o.organization_type
            FROM drivers.driver_profiles p
            JOIN organizations.organizations o ON o.id=p.org_id
            LEFT JOIN identity.users u ON u.id=p.user_id
            WHERE p.id=@driver_id AND p.org_id=@organization_id;

            SELECT DISTINCT ON (document_type)
                   document_type,status,object_key,sha256,expires_at,evidence_kind
            FROM drivers.driver_documents
            WHERE driver_id=@driver_id AND org_id=@organization_id
            ORDER BY document_type,created_at DESC,id DESC
            """;
        await using var command = new NpgsqlCommand(
            sql,
            (NpgsqlConnection)connection,
            (NpgsqlTransaction)transaction);
        command.Parameters.Add(P("driver_id", NpgsqlDbType.Uuid, driverId));
        command.Parameters.Add(P("organization_id", NpgsqlDbType.Uuid, organizationId));
        command.Parameters.Add(P("service_area_id", NpgsqlDbType.Uuid, serviceAreaId));
        command.Parameters.Add(P("city_id", NpgsqlDbType.Uuid, cityId));
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);

        DriverProfileRow? profile = null;
        if (await reader.ReadAsync(cancellationToken))
        {
            profile = new(
                reader.GetGuid(0),
                reader.GetGuid(1),
                reader.GetGuid(2),
                reader.GetGuid(3),
                reader.GetString(4),
                reader.GetString(5),
                reader.GetString(6),
                reader.IsDBNull(7) ? null : reader.GetString(7),
                reader.GetBoolean(8),
                reader.IsDBNull(9) ? null : reader.GetBoolean(9),
                reader.GetString(10),
                reader.GetString(11));
        }

        if (!await reader.NextResultAsync(cancellationToken))
        {
            throw new AssignmentInfrastructureException(
                "Assignment visibility driver-document result is missing.");
        }

        var documents = new Dictionary<string, DriverDocumentSnapshot>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            var type = reader.GetString(0);
            documents[type] = new DriverDocumentSnapshot(
                type,
                reader.GetString(1),
                reader.GetString(5),
                reader.IsDBNull(2) ? null : reader.GetString(2),
                reader.IsDBNull(3) ? null : reader.GetFieldValue<byte[]>(3),
                reader.IsDBNull(4) ? null : reader.GetFieldValue<DateTimeOffset>(4));
        }

        if (profile is null)
        {
            return null;
        }

        return new DriverEligibilitySnapshot(
            profile.DriverId,
            profile.OrganizationId,
            profile.UserId,
            profile.HomeCityId,
            profile.DriverType,
            profile.VehicleType,
            profile.ProfileStatus,
            profile.UserStatus,
            profile.MembershipActive,
            profile.ServiceAreaEligible,
            documents,
            profile.PolicyVersion,
            profile.OrganizationType);
    }

    private static NpgsqlParameter P(string name, NpgsqlDbType type, object? value) => new(name, type)
    {
        Value = value ?? DBNull.Value,
    };

    private sealed record DriverProfileRow(
        Guid DriverId,
        Guid OrganizationId,
        Guid UserId,
        Guid HomeCityId,
        string DriverType,
        string VehicleType,
        string ProfileStatus,
        string? UserStatus,
        bool MembershipActive,
        bool? ServiceAreaEligible,
        string PolicyVersion,
        string OrganizationType);
}

public sealed class PostgreSqlAssignmentReplayEvidenceReader : IAssignmentReplayEvidenceReader
{
    public async Task<AssignmentReplayEvidence> ReadAsync(
        DbConnection connection,
        DbTransaction transaction,
        Guid organizationId,
        Guid assignmentId,
        Guid orderId,
        Guid driverId,
        long costCents,
        CancellationToken cancellationToken)
    {
        const string assignmentSql =
            """
            SELECT id,order_id,driver_id,status,cost_cents
            FROM dispatch.assignments
            WHERE id=@assignment_id AND order_id=@order_id AND driver_id=@driver_id
              AND cost_cents=@cost_cents
              AND (owner_org_id=@organization_id OR operator_org_id=@organization_id)
            """;
        var npgsqlConnection = (NpgsqlConnection)connection;
        var npgsqlTransaction = (NpgsqlTransaction)transaction;
        int assignmentCount;
        Guid? foundAssignmentId;
        Guid? foundOrderId;
        Guid? foundDriverId;
        string? status;
        long? foundCost;
        await using (var command = new NpgsqlCommand(assignmentSql, npgsqlConnection, npgsqlTransaction))
        {
            command.Parameters.Add(P("assignment_id", NpgsqlDbType.Uuid, assignmentId));
            command.Parameters.Add(P("order_id", NpgsqlDbType.Uuid, orderId));
            command.Parameters.Add(P("driver_id", NpgsqlDbType.Uuid, driverId));
            command.Parameters.Add(P("cost_cents", NpgsqlDbType.Bigint, costCents));
            command.Parameters.Add(P("organization_id", NpgsqlDbType.Uuid, organizationId));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                assignmentCount = 1;
                foundAssignmentId = reader.GetGuid(0);
                foundOrderId = reader.GetGuid(1);
                foundDriverId = reader.GetGuid(2);
                status = reader.GetString(3);
                foundCost = reader.GetInt64(4);
            }
            else
            {
                assignmentCount = 0;
                foundAssignmentId = null;
                foundOrderId = null;
                foundDriverId = null;
                status = null;
                foundCost = null;
            }
        }

        const string eventSql =
            """
            SELECT count(*)::integer,min(payload->>'previous_status'),min(payload->>'new_status')
            FROM orders.order_events
            WHERE order_id=@order_id AND event_type='ORDER_STATUS_CHANGED'
              AND (owner_org_id=@organization_id OR operator_org_id=@organization_id)
              AND payload->>'assignment_id'=@assignment_id_text
            """;
        int eventCount;
        string? previousStatus;
        string? newStatus;
        await using (var command = new NpgsqlCommand(eventSql, npgsqlConnection, npgsqlTransaction))
        {
            command.Parameters.Add(P("order_id", NpgsqlDbType.Uuid, orderId));
            command.Parameters.Add(P("organization_id", NpgsqlDbType.Uuid, organizationId));
            command.Parameters.Add(P("assignment_id_text", NpgsqlDbType.Text, assignmentId.ToString("D")));
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            await reader.ReadAsync(cancellationToken);
            eventCount = reader.GetInt32(0);
            previousStatus = reader.IsDBNull(1) ? null : reader.GetString(1);
            newStatus = reader.IsDBNull(2) ? null : reader.GetString(2);
        }

        return new(
            assignmentCount,
            foundAssignmentId,
            foundOrderId,
            foundDriverId,
            status,
            foundCost,
            eventCount,
            previousStatus,
            newStatus);
    }

    private static NpgsqlParameter P(string name, NpgsqlDbType type, object? value) => new(name, type)
    {
        Value = value ?? DBNull.Value,
    };
}
