using System.Security.Cryptography;
using System.Text.Json;
using Locations.Application.Locations;
using Npgsql;
using NpgsqlTypes;

namespace Locations.Infrastructure.Locations;

/// <summary>
/// CREATE-LOCATION-KEY-REUSE-2026-12-26: binds the Idempotency-Key of a createLocation request to its canonical
/// request in <c>platform.idempotency_keys</c>, like the other operations that take a key. The row is written in the
/// transaction that creates the location, so a request that creates nothing leaves the key free. It keeps no response
/// body (no address, contact or coordinate is copied into it); a replay reads the location by <c>resource_id</c>.
/// OPS-003 purges it like any other row, after which the key creates a new location, as createQuote does after
/// PRC-001-DEF-002.
/// </summary>
internal static class LocationCreateIdempotency
{
    internal const string Scope = "GEO-001:CREATE_LOCATION";

    internal const int CreatedStatus = 201;

    /// <summary>The INC-001 and DRV-DOC-001 lifetime; OPS-003 purges the row only once it is also older than 72 hours.</summary>
    internal static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>
    /// SHA-256 of the canonical request as the service stores it: the phone is already normalized to its ten digits
    /// (ORD-PHONE-PLUS52-LOCATIONS-2026-10-03), so the same number typed with +52 or separators is the same request.
    /// The actor is not part of it, as in createQuote. The hash is an unkeyed fingerprint of personal data that lives
    /// only until the OPS-003 purge, like the createQuote one (X13).
    /// </summary>
    internal static byte[] ComputeRequestHash(CreateLocationCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("organization_id", command.OrganizationId);
            writer.WriteString("city_id", command.CityId);
            WriteNullable(writer, "service_area_id", command.ServiceAreaId);
            WriteNullable(writer, "operating_zone_id", command.OperatingZoneId);
            writer.WriteString("address_text", command.AddressText);
            writer.WriteString("address_summary", command.AddressSummary);
            WriteNullable(writer, "contact_name", command.ContactName);
            WriteNullable(writer, "phone", command.Phone);
            writer.WriteNumber("lat", command.Lat);
            writer.WriteNumber("lng", command.Lng);
            writer.WriteEndObject();
        }

        return SHA256.HashData(stream.ToArray());
    }

    /// <summary>
    /// The location an earlier request with the same key and the same canonical request created, or null when the key
    /// is free. Another request under the key is <see cref="LocationIdempotencyConflictException"/>; a row this
    /// operation would never write fails closed.
    /// </summary>
    internal static async Task<Guid?> FindBoundLocationAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid organizationId,
        string idempotencyKey,
        byte[] requestHash,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            SELECT request_hash,response_status,resource_id
            FROM platform.idempotency_keys
            WHERE owner_org_id=@owner AND scope=@scope AND idempotency_key=@key
            """,
            connection,
            transaction);
        AddKey(command, organizationId, idempotencyKey);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            return null;
        }

        if (!CryptographicOperations.FixedTimeEquals(reader.GetFieldValue<byte[]>(0), requestHash))
        {
            throw new LocationIdempotencyConflictException();
        }

        if (reader.IsDBNull(1) || reader.GetInt32(1) != CreatedStatus || reader.IsDBNull(2))
        {
            throw new LocationServiceUnavailableException("The location idempotency record is not in the expected state.");
        }

        return reader.GetGuid(2);
    }

    internal static async Task BindAsync(
        NpgsqlConnection connection,
        NpgsqlTransaction transaction,
        Guid organizationId,
        string idempotencyKey,
        byte[] requestHash,
        Guid locationId,
        DateTimeOffset createdAt,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(
            """
            INSERT INTO platform.idempotency_keys(
              owner_org_id,scope,idempotency_key,request_hash,response_status,response_body,
              resource_id,created_at,expires_at)
            VALUES (@owner,@scope,@key,@hash,@status,NULL,@resource,@created,@expires)
            """,
            connection,
            transaction);
        AddKey(command, organizationId, idempotencyKey);
        command.Parameters.Add(new NpgsqlParameter("hash", NpgsqlDbType.Bytea) { Value = requestHash });
        command.Parameters.Add(new NpgsqlParameter("status", NpgsqlDbType.Integer) { Value = CreatedStatus });
        command.Parameters.Add(new NpgsqlParameter("resource", NpgsqlDbType.Uuid) { Value = locationId });
        command.Parameters.Add(new NpgsqlParameter("created", NpgsqlDbType.TimestampTz) { Value = createdAt });
        command.Parameters.Add(new NpgsqlParameter("expires", NpgsqlDbType.TimestampTz) { Value = createdAt + Lifetime });
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static void AddKey(NpgsqlCommand command, Guid organizationId, string idempotencyKey)
    {
        command.Parameters.Add(new NpgsqlParameter("owner", NpgsqlDbType.Uuid) { Value = organizationId });
        command.Parameters.Add(new NpgsqlParameter("scope", NpgsqlDbType.Text) { Value = Scope });
        command.Parameters.Add(new NpgsqlParameter("key", NpgsqlDbType.Text) { Value = idempotencyKey });
    }

    private static void WriteNullable(Utf8JsonWriter writer, string name, Guid? value)
    {
        if (value is { } actual) writer.WriteString(name, actual); else writer.WriteNull(name);
    }

    private static void WriteNullable(Utf8JsonWriter writer, string name, string? value)
    {
        if (value is null) writer.WriteNull(name); else writer.WriteString(name, value);
    }
}
