using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Incidents.Application.Incidents;
using Incidents.Domain;
using Incidents.Infrastructure.Persistence;
using Microsoft.Extensions.Options;
using Npgsql;
using NpgsqlTypes;
using Paqueteria.Application;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Idempotency;
using Paqueteria.Application.Tenancy;
using Paqueteria.Infrastructure.Tenancy;

namespace Incidents.Infrastructure.Incidents;

/// <summary>
/// Opens an INC-001 incident. The incident is the precondition of the ORD-002
/// <c>FAILED_ATTEMPT</c> transition, never a substitute for it: this service never writes
/// <c>orders.orders</c>, so the authoritative state machine stays the only writer of order state.
/// </summary>
public sealed partial class PostgreSqlIncidentService(
    TenantTransactionContext<IncidentsDbContext> transactionContext,
    IAppendOnlyAuditWriter auditWriter,
    IAuditPayloadRedactor redactor,
    IIncidentPiiProtector piiProtector,
    IOptions<IncidentsOptions> options,
    IClock clock) : IIncidentService
{
    internal const string IdempotencyScope = "INC-001:OPEN_INCIDENT";
    internal const string AuditAction = "incidents.incident.opened";
    internal const string AuditEntityType = "incident";

    /// <summary>The HTTP status each operation stores beside its replayable response.</summary>
    private const int OpenedResponseStatus = 201;

    /// <summary>
    /// The idempotency reservation outlives the request so a retry after a network failure
    /// replays the original incident instead of opening a second one for the same attempt.
    /// </summary>
    private static readonly TimeSpan ReservationLifetime = TimeSpan.FromHours(24);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public async Task<IncidentResult> OpenAsync(
        OpenIncidentCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        var now = UtcMicrosecondPrecision.Normalize(clock.UtcNow);
        var policy = options.Value.OperationalPolicy;
        if (!policy.IsValid)
        {
            // A deployment configured outside the bounded operational surface serves nothing.
            throw new IncidentInfrastructureException("The incident operational policy is invalid.");
        }

        if (!IncidentRequestPolicy.IsValidCommandShape(command) ||
            !IdempotencyKeyPolicy.IsValid(command.IdempotencyKey) ||
            // The endpoint already refused an expired report with OFFLINE_OPERATION_EXPIRED before
            // calling here; this second evaluation of the same rule fails closed for any other caller.
            !new IncidentOccurrenceAgePolicy(policy).IsAccepted(command.OccurredAt, now) ||
            !policy.IsAllowedEvidenceCount(command.EvidenceProofIds.Count))
        {
            throw new IncidentConflictException("INVALID_REQUEST");
        }

        _ = IncidentContract.TryParseReasonCode(command.ReasonCode, out var reasonCode);
        var occurredAt = UtcMicrosecondPrecision.Normalize(command.OccurredAt);
        var requestHash = ComputeRequestHash(command, occurredAt);

        try
        {
            // ADP-001: the ciphertext is bound to the incident row and the order owner organization,
            // so the owner is read (and authorized) in a read-only transaction first. The order's
            // owner never changes; the writing transaction below re-checks it.
            var incidentId = Guid.NewGuid();
            var authorized = await transactionContext.ExecuteAsync(
                new TenantDatabaseExecutionContext(command.ActorId, [command.OrganizationId]),
                async (dbContext, token) => await IncidentsSql.ReadAuthorizedOrderAsync(
                    dbContext,
                    command.OrderId,
                    command.ActorId,
                    command.OrganizationId,
                    command.MfaSatisfied,
                    token) ?? throw new IncidentNotFoundException(),
                cancellationToken);
            var ownerOrganizationId = authorized.OwnerOrganizationId;

            // INC-FAILED-ATTEMPT-DISPATCH-DECIDES-2026-10-11: dispatch sends the complete report and a
            // driver the bare one; what the server records follows from who reports. Nothing has been
            // written yet, so a mismatch is the same invalid request as any other malformed opening.
            if (!IncidentRequestPolicy.IsValidReportShape(command, authorized.Reporter))
            {
                throw new IncidentConflictException("INVALID_REQUEST");
            }

            var report = ResolveReport(command, authorized.Reporter, reasonCode);
            var slaDueAt = UtcMicrosecondPrecision.Normalize(policy.DueAt(occurredAt, report.Severity));

            // The description is protected before the writing transaction opens. If protection is
            // unavailable the request ends as 503 having written no incident, no evidence, no
            // idempotency reservation and no audit entry. A driver report's description is the
            // fixed sentence built from its reason, protected exactly the same way.
            var protectedDescription = await ProtectDescriptionAsync(
                new IncidentPiiBinding(ownerOrganizationId, incidentId),
                report.Description,
                cancellationToken);

            return await transactionContext.ExecuteAsync(
                new TenantDatabaseExecutionContext(command.ActorId, [command.OrganizationId]),
                async (dbContext, token) =>
                {
                    var order = await IncidentsSql.ReadAuthorizedOrderAsync(
                        dbContext,
                        command.OrderId,
                        command.ActorId,
                        command.OrganizationId,
                        command.MfaSatisfied,
                        token) ?? throw new IncidentNotFoundException();
                    // A membership that changed between the two transactions changes who reports;
                    // the request is then answered as a conflict rather than recorded under the
                    // other reporter's rules.
                    if (order.OwnerOrganizationId != ownerOrganizationId ||
                        order.Reporter != authorized.Reporter)
                    {
                        throw new IncidentConflictException("CONFLICT");
                    }

                    await IncidentsSql.AcquireIdempotencyLockAsync(
                        dbContext,
                        command.OrganizationId,
                        IdempotencyScope,
                        command.IdempotencyKey,
                        token);

                    var replay = await ReadReplayAsync(dbContext, command, requestHash, token);
                    if (replay is not null)
                    {
                        return replay;
                    }

                    // Nothing can be returned before custody was acquired: ORD-002 and ADR-014
                    // own that precondition, so INC-001 refuses an opening whose next action the
                    // state machine could never honour instead of persisting it beside
                    // custody_acquired=false. A driver report records no next action; only its
                    // opening state is judged here.
                    if (!IncidentOrderStatePolicy.IsAllowedNextAction(
                            order.Status,
                            order.CustodyAcquired,
                            report.NextAction))
                    {
                        throw new IncidentConflictException("ORDER_STATE_NOT_ALLOWED");
                    }

                    var ownedProofs = await IncidentsSql.CountOwnedProofsAsync(
                        dbContext,
                        command.OrderId,
                        command.OrganizationId,
                        command.EvidenceProofIds,
                        token);
                    if (ownedProofs != command.EvidenceProofIds.Count)
                    {
                        throw new IncidentConflictException("EVIDENCE_NOT_AVAILABLE");
                    }

                    var recordedAt = order.RecordedAt(now);

                    var result = new IncidentResult(
                        incidentId,
                        command.OrderId,
                        IncidentContract.Open,
                        report.Severity.ToContractValue(),
                        command.IncidentType,
                        command.ReasonCode,
                        report.NextAction?.ToContractValue(),
                        order.CustodyAcquired,
                        occurredAt,
                        slaDueAt,
                        command.EvidenceProofIds);

                    await InsertReservationAsync(
                        dbContext, command.OrganizationId, IdempotencyScope, command.IdempotencyKey,
                        requestHash, recordedAt, token);
                    await InsertIncidentAsync(
                        dbContext, command, order, result, protectedDescription, recordedAt, token);
                    await InsertEvidenceAsync(dbContext, command, order, result, recordedAt, token);
                    await WriteAuditAsync(dbContext, command, result, recordedAt, token);
                    await CompleteReservationAsync(
                        dbContext, command.OrganizationId, IdempotencyScope, command.IdempotencyKey,
                        requestHash, OpenedResponseStatus, result, recordedAt, token);
                    return result;
                },
                cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (IncidentException)
        {
            throw;
        }
        catch (PostgresException exception) when (
            exception.SqlState is PostgresErrorCodes.UniqueViolation
                or PostgresErrorCodes.SerializationFailure
                or PostgresErrorCodes.ForeignKeyViolation
                or PostgresErrorCodes.CheckViolation)
        {
            throw new IncidentConflictException("CONFLICT");
        }
        catch (Exception exception) when (exception is PostgresException or NpgsqlException)
        {
            throw new IncidentInfrastructureException("The incident store is unavailable.", exception);
        }
    }

    /// <summary>
    /// Turns the accepted description into the ciphertext AI-06 persists. Failure is never
    /// silent and never degrades to storing the plaintext: the caller gets an infrastructure
    /// failure, which the endpoint publishes as 503, before anything is written.
    /// </summary>
    private Task<ProtectedPii> ProtectDescriptionAsync(
        IncidentPiiBinding binding,
        string description,
        CancellationToken cancellationToken) =>
        ProtectPiiAsync(
            binding,
            IncidentPiiField.Description,
            description,
            "Incident description protection is unavailable.",
            cancellationToken);

    /// <summary>
    /// Protects one incident free-text value outside any database transaction. A failure, or a
    /// protector that answers without a ciphertext or key version, is an infrastructure failure.
    /// </summary>
    private async Task<ProtectedPii> ProtectPiiAsync(
        IncidentPiiBinding binding,
        IncidentPiiField field,
        string plaintext,
        string unavailableMessage,
        CancellationToken cancellationToken)
    {
        try
        {
            // ADP-001: the protector selects the key version (Key Vault in production, the
            // server-configured synthetic label for the mock); a client never supplies it.
            var protectedValue = await piiProtector.ProtectAsync(binding, field, plaintext, cancellationToken);
            if (protectedValue is not { Ciphertext.Length: > 0 } ||
                string.IsNullOrWhiteSpace(protectedValue.KeyVersion))
            {
                throw new IncidentPiiProtectionUnavailableException();
            }

            return new ProtectedPii(protectedValue.Ciphertext, protectedValue.KeyVersion);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception)
        {
            throw new IncidentInfrastructureException(unavailableMessage, exception);
        }
    }

    /// <summary>
    /// INC-FAILED-ATTEMPT-DISPATCH-DECIDES-2026-10-11: the report the server records. Dispatch
    /// reports what it sent; a driver report gets the severity of its reason, the fixed description
    /// built from it and no next action, so dispatch decides.
    /// </summary>
    private static IncidentReport ResolveReport(
        OpenIncidentCommand command,
        IncidentReporter reporter,
        IncidentReasonCode reasonCode)
    {
        if (reporter == IncidentReporter.Driver)
        {
            return new IncidentReport(
                IncidentDriverReportPolicy.Severity(reasonCode),
                IncidentDriverReportPolicy.Description(reasonCode),
                null);
        }

        _ = IncidentContract.TryParseSeverity(command.Severity, out var severity);
        _ = IncidentContract.TryParseNextAction(command.NextAction, out var nextAction);
        return new IncidentReport(severity, command.Description!, nextAction);
    }

    /// <summary>
    /// The canonical form of an opening request, exactly as the client sent it: an absent severity,
    /// description or next action is hashed as null, so a driver report and its retry replay while
    /// the values the server derives never enter the request's identity. Evidence order is
    /// irrelevant to the identity of the attempt, so it is sorted before hashing and a reordered
    /// retry still replays. A dispatch report hashes exactly as it did before.
    /// </summary>
    private static byte[] ComputeRequestHash(OpenIncidentCommand command, DateTimeOffset occurredAt)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("tenant", command.OrganizationId.ToString("D"));
            writer.WriteString("order_id", command.OrderId.ToString("D"));
            writer.WriteString("incident_type", command.IncidentType);
            writer.WriteString("severity", command.Severity);
            writer.WriteString("reason_code", command.ReasonCode);
            writer.WriteString("next_action", command.NextAction);
            writer.WriteString("occurred_at", occurredAt.UtcDateTime.ToString("O"));
            if (command.Description is null)
            {
                writer.WriteNull("description");
            }
            else
            {
                writer.WriteBase64String("description", Encoding.UTF8.GetBytes(command.Description));
            }
            writer.WritePropertyName("evidence_proof_ids");
            writer.WriteStartArray();
            foreach (var proofId in command.EvidenceProofIds.Order())
            {
                writer.WriteStringValue(proofId.ToString("D"));
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return SHA256.HashData(stream.ToArray());
    }

    private static async Task<IncidentResult?> ReadReplayAsync(
        IncidentsDbContext context,
        OpenIncidentCommand command,
        byte[] requestHash,
        CancellationToken cancellationToken)
    {
        var result = await ReadStoredResultAsync(
            context,
            command.OrganizationId,
            IdempotencyScope,
            command.IdempotencyKey,
            requestHash,
            OpenedResponseStatus,
            cancellationToken);
        if (result is null)
        {
            return null;
        }

        if (result.OrderId != command.OrderId ||
            result.Status != IncidentContract.Open)
        {
            throw new IncidentConflictException("IDEMPOTENCY_CORRUPT");
        }

        var (connection, transaction) = IncidentsSql.Database(context);
        // The stored response is only trusted once the incident it names is still present in this
        // tenant with the attributes the replay is about to hand back. Status is the one attribute
        // a later resolution legitimately moves, so the replay still returns the original OPEN
        // response once the incident has been closed.
        await using var stored = new NpgsqlCommand(
            """
            SELECT i.order_id,i.status,i.severity,i.incident_type,i.reason_code,i.next_action,
                   i.custody_acquired,i.occurred_at,i.sla_due_at,
                   (SELECT count(*) FROM incidents.incident_evidence e WHERE e.incident_id=i.id)
            FROM incidents.incidents i
            WHERE i.id=@incident
            """,
            connection,
            transaction);
        stored.Parameters.Add(IncidentsSql.P("incident", NpgsqlDbType.Uuid, result.Id));
        await using var storedReader = await stored.ExecuteReaderAsync(cancellationToken);
        if (!await storedReader.ReadAsync(cancellationToken) ||
            storedReader.GetGuid(0) != command.OrderId ||
            !IncidentContract.TryParseStatus(storedReader.GetString(1), out _) ||
            storedReader.GetString(2) != result.Severity ||
            storedReader.GetString(3) != result.IncidentType ||
            storedReader.GetString(4) != result.ReasonCode ||
            (storedReader.IsDBNull(5) ? null : storedReader.GetString(5)) != result.NextAction ||
            storedReader.GetBoolean(6) != result.CustodyAcquired ||
            storedReader.GetFieldValue<DateTimeOffset>(7) != result.OccurredAt ||
            storedReader.GetFieldValue<DateTimeOffset>(8) != result.SlaDueAt ||
            storedReader.GetInt64(9) != result.EvidenceProofIds.Count)
        {
            throw new IncidentConflictException("IDEMPOTENCY_CORRUPT");
        }

        return result;
    }

    /// <summary>
    /// Reads the response an idempotency record stored for this tenant, scope and key. A different
    /// request under the same key is an idempotency conflict; an incomplete or unreadable record,
    /// or one whose response does not name the resource it was recorded for, fails closed.
    /// </summary>
    private static async Task<IncidentResult?> ReadStoredResultAsync(
        IncidentsDbContext context,
        Guid organizationId,
        string scope,
        string idempotencyKey,
        byte[] requestHash,
        int responseStatus,
        CancellationToken cancellationToken)
    {
        var (connection, transaction) = IncidentsSql.Database(context);
        await using var reservation = new NpgsqlCommand(
            """
            SELECT request_hash,response_status,response_body::text,resource_id
            FROM platform.idempotency_keys
            WHERE owner_org_id=@owner AND scope=@scope AND idempotency_key=@key
            """,
            connection,
            transaction);
        reservation.Parameters.Add(IncidentsSql.P("owner", NpgsqlDbType.Uuid, organizationId));
        reservation.Parameters.Add(IncidentsSql.P("scope", NpgsqlDbType.Text, scope));
        reservation.Parameters.Add(IncidentsSql.P("key", NpgsqlDbType.Text, idempotencyKey));
        Guid resourceId;
        string responseBody;
        await using (var reader = await reservation.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            if (!CryptographicOperations.FixedTimeEquals(reader.GetFieldValue<byte[]>(0), requestHash))
            {
                throw new IncidentConflictException("IDEMPOTENCY_CONFLICT");
            }

            if (reader.IsDBNull(1) ||
                reader.GetInt32(1) != responseStatus ||
                reader.IsDBNull(2) ||
                reader.IsDBNull(3))
            {
                throw new IncidentConflictException("IDEMPOTENCY_CORRUPT");
            }

            responseBody = reader.GetString(2);
            resourceId = reader.GetGuid(3);
        }

        IncidentResult result;
        try
        {
            result = JsonSerializer.Deserialize<IncidentResult>(responseBody, JsonOptions)
                ?? throw new IncidentConflictException("IDEMPOTENCY_CORRUPT");
        }
        catch (JsonException)
        {
            throw new IncidentConflictException("IDEMPOTENCY_CORRUPT");
        }

        if (result.Id != resourceId)
        {
            throw new IncidentConflictException("IDEMPOTENCY_CORRUPT");
        }

        return result;
    }

    private static async Task InsertReservationAsync(
        IncidentsDbContext context,
        Guid organizationId,
        string scope,
        string idempotencyKey,
        byte[] requestHash,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (connection, transaction) = IncidentsSql.Database(context);
        await using var reservation = new NpgsqlCommand(
            """
            INSERT INTO platform.idempotency_keys(
              owner_org_id,scope,idempotency_key,request_hash,response_status,response_body,
              resource_id,created_at,expires_at)
            VALUES (@owner,@scope,@key,@hash,NULL,NULL,NULL,@now,@expires)
            """,
            connection,
            transaction);
        reservation.Parameters.Add(IncidentsSql.P("owner", NpgsqlDbType.Uuid, organizationId));
        reservation.Parameters.Add(IncidentsSql.P("scope", NpgsqlDbType.Text, scope));
        reservation.Parameters.Add(IncidentsSql.P("key", NpgsqlDbType.Text, idempotencyKey));
        reservation.Parameters.Add(IncidentsSql.P("hash", NpgsqlDbType.Bytea, requestHash));
        reservation.Parameters.Add(IncidentsSql.P("now", NpgsqlDbType.TimestampTz, now));
        reservation.Parameters.Add(IncidentsSql.P("expires", NpgsqlDbType.TimestampTz, now + ReservationLifetime));
        await reservation.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task InsertIncidentAsync(
        IncidentsDbContext context,
        OpenIncidentCommand command,
        AuthorizedOrder order,
        IncidentResult result,
        ProtectedPii description,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (connection, transaction) = IncidentsSql.Database(context);
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO incidents.incidents(
              id,order_id,owner_org_id,operator_org_id,incident_type,severity,status,
              custody_acquired,description_ciphertext,pii_key_version,
              reason_code,next_action,occurred_at,sla_due_at,created_by,created_at)
            VALUES (
              @id,@order,@owner,@operator,@incident_type,@severity,'OPEN',
              @custody,@description,@pii_key_version,
              @reason_code,@next_action,@occurred,@sla_due,@actor,@now)
            """,
            connection,
            transaction);
        insert.Parameters.Add(IncidentsSql.P("id", NpgsqlDbType.Uuid, result.Id));
        insert.Parameters.Add(IncidentsSql.P("order", NpgsqlDbType.Uuid, command.OrderId));
        insert.Parameters.Add(IncidentsSql.P("owner", NpgsqlDbType.Uuid, order.OwnerOrganizationId));
        insert.Parameters.Add(IncidentsSql.P("operator", NpgsqlDbType.Uuid, order.OperatorOrganizationId));
        insert.Parameters.Add(IncidentsSql.P("incident_type", NpgsqlDbType.Text, command.IncidentType));
        insert.Parameters.Add(IncidentsSql.P("severity", NpgsqlDbType.Text, result.Severity));
        insert.Parameters.Add(IncidentsSql.P("custody", NpgsqlDbType.Boolean, result.CustodyAcquired));
        // The description reaches the store only as AI-06 ciphertext; the plaintext is never bound.
        insert.Parameters.Add(IncidentsSql.P("description", NpgsqlDbType.Bytea, description.Ciphertext));
        insert.Parameters.Add(IncidentsSql.P("pii_key_version", NpgsqlDbType.Text, description.KeyVersion));
        insert.Parameters.Add(IncidentsSql.P("reason_code", NpgsqlDbType.Text, command.ReasonCode));
        // NULL for a driver report: dispatch decides (INC-FAILED-ATTEMPT-DISPATCH-DECIDES-2026-10-11).
        insert.Parameters.Add(IncidentsSql.P("next_action", NpgsqlDbType.Text, result.NextAction));
        insert.Parameters.Add(IncidentsSql.P("occurred", NpgsqlDbType.TimestampTz, result.OccurredAt));
        insert.Parameters.Add(IncidentsSql.P("sla_due", NpgsqlDbType.TimestampTz, result.SlaDueAt));
        insert.Parameters.Add(IncidentsSql.P("actor", NpgsqlDbType.Uuid, command.ActorId));
        insert.Parameters.Add(IncidentsSql.P("now", NpgsqlDbType.TimestampTz, now));
        RequireOne(await insert.ExecuteNonQueryAsync(cancellationToken), "The incident was not inserted.");
    }

    private static async Task InsertEvidenceAsync(
        IncidentsDbContext context,
        OpenIncidentCommand command,
        AuthorizedOrder order,
        IncidentResult result,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (connection, transaction) = IncidentsSql.Database(context);
        await using var insert = new NpgsqlCommand(
            """
            INSERT INTO incidents.incident_evidence(
              id,incident_id,order_id,owner_org_id,operator_org_id,proof_id,created_by,created_at)
            SELECT gen_random_uuid(),@incident,@order,@owner,@operator,proof_id,@actor,@now
            FROM unnest(@proofs) AS proof_id
            """,
            connection,
            transaction);
        insert.Parameters.Add(IncidentsSql.P("incident", NpgsqlDbType.Uuid, result.Id));
        insert.Parameters.Add(IncidentsSql.P("order", NpgsqlDbType.Uuid, command.OrderId));
        insert.Parameters.Add(IncidentsSql.P("owner", NpgsqlDbType.Uuid, order.OwnerOrganizationId));
        insert.Parameters.Add(IncidentsSql.P("operator", NpgsqlDbType.Uuid, order.OperatorOrganizationId));
        insert.Parameters.Add(IncidentsSql.P("actor", NpgsqlDbType.Uuid, command.ActorId));
        insert.Parameters.Add(IncidentsSql.P("now", NpgsqlDbType.TimestampTz, now));
        insert.Parameters.Add(IncidentsSql.P(
            "proofs",
            NpgsqlDbType.Array | NpgsqlDbType.Uuid,
            command.EvidenceProofIds.ToArray()));
        RequireOne(
            await insert.ExecuteNonQueryAsync(cancellationToken),
            "The incident evidence was not inserted.",
            command.EvidenceProofIds.Count);
    }

    private async Task WriteAuditAsync(
        IncidentsDbContext context,
        OpenIncidentCommand command,
        IncidentResult result,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        using var document = JsonDocument.Parse(
            JsonSerializer.Serialize(new
            {
                order_id = command.OrderId,
                incident_type = command.IncidentType,
                severity = result.Severity,
                reason_code = result.ReasonCode,
                next_action = result.NextAction,
                custody_acquired = result.CustodyAcquired,
                occurred_at = result.OccurredAt,
                sla_due_at = result.SlaDueAt,
                evidence_count = result.EvidenceProofIds.Count,
            }, JsonOptions));
        var (connection, transaction) = IncidentsSql.Database(context);
        await auditWriter.WriteAsync(
            connection,
            transaction,
            new AuditEntry(
                Guid.NewGuid(),
                command.OrganizationId,
                command.ActorId,
                AuditAction,
                AuditEntityType,
                result.Id,
                command.RequestId,
                redactor.Redact(document.RootElement),
                now),
            cancellationToken);
    }

    private static async Task CompleteReservationAsync(
        IncidentsDbContext context,
        Guid organizationId,
        string scope,
        string idempotencyKey,
        byte[] requestHash,
        int responseStatus,
        IncidentResult result,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var (connection, transaction) = IncidentsSql.Database(context);
        await using var complete = new NpgsqlCommand(
            """
            UPDATE platform.idempotency_keys
            SET response_status=@status,response_body=@response,resource_id=@resource,expires_at=@expires
            WHERE owner_org_id=@owner AND scope=@scope AND idempotency_key=@key
              AND request_hash=@hash AND response_status IS NULL
            """,
            connection,
            transaction);
        complete.Parameters.Add(IncidentsSql.P("status", NpgsqlDbType.Integer, responseStatus));
        complete.Parameters.Add(IncidentsSql.P(
            "response",
            NpgsqlDbType.Jsonb,
            JsonSerializer.Serialize(result, JsonOptions)));
        complete.Parameters.Add(IncidentsSql.P("resource", NpgsqlDbType.Uuid, result.Id));
        complete.Parameters.Add(IncidentsSql.P("expires", NpgsqlDbType.TimestampTz, now + ReservationLifetime));
        complete.Parameters.Add(IncidentsSql.P("owner", NpgsqlDbType.Uuid, organizationId));
        complete.Parameters.Add(IncidentsSql.P("scope", NpgsqlDbType.Text, scope));
        complete.Parameters.Add(IncidentsSql.P("key", NpgsqlDbType.Text, idempotencyKey));
        complete.Parameters.Add(IncidentsSql.P("hash", NpgsqlDbType.Bytea, requestHash));
        if (await complete.ExecuteNonQueryAsync(cancellationToken) != 1)
        {
            throw new IncidentConflictException("IDEMPOTENCY_CONFLICT");
        }
    }

    private static void RequireOne(int affected, string message, int expected = 1)
    {
        if (affected != expected)
        {
            throw new IncidentInfrastructureException(message);
        }
    }
}

/// <summary>A protected description or resolution reason and the key version stored beside it.</summary>
internal readonly record struct ProtectedPii(byte[] Ciphertext, string KeyVersion);

/// <summary>
/// What an opening records: the reporter's severity, description and next action, or for a driver
/// report the ones the server derives (<see cref="IncidentDriverReportPolicy"/>).
/// </summary>
internal readonly record struct IncidentReport(
    IncidentSeverity Severity,
    string Description,
    IncidentNextAction? NextAction);

public sealed class DisabledIncidentService : IIncidentService
{
    public Task<IncidentResult> OpenAsync(
        OpenIncidentCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new IncidentInfrastructureException("The incident module is disabled.");
    }

    public Task<IncidentResult> ResolveAsync(
        ResolveIncidentCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        throw new IncidentInfrastructureException("The incident module is disabled.");
    }
}
