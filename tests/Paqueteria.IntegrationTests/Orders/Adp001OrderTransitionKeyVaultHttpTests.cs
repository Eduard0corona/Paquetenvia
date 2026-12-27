using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Identity.Infrastructure.Mock;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using Paqueteria.Infrastructure.Security.Pii;

namespace Paqueteria.IntegrationTests.Orders;

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (AI-08 OPS-006 part G) through the real API and PostgreSQL with the
/// production <c>AzureKeyVault</c> protector selected by <c>Orders:PiiProtector</c> and only the Key Vault key replaced
/// by an in-memory fake (no Azure access): an unreachable vault answers 503 with nothing written and a same-key retry
/// commits once the vault answers, then replays without it; a reachable one stores the server-chosen key version; the
/// dispatcher's reason reaches no response, log, event, audit, outbox or stored response.
/// </summary>
public sealed class Adp001OrderTransitionKeyVaultHttpTests(OrderTransitionGuardsHttpFixture fixture)
    : IClassFixture<OrderTransitionGuardsHttpFixture>
{
    private const string Reason = "Cancelada a pedido de Persona Sintetica Centinela";

    [Fact]
    public async Task An_unavailable_key_vault_answers_503_without_effects_and_a_same_key_retry_commits_then_replays()
    {
        var orderId = await fixture.SeedOrderAsync("DRAFT", 1, claimWindowSet: false);
        var key = $"adp001-ord-down-{Guid.NewGuid():N}";
        var before = await fixture.ReadOrderAsync(orderId);
        var downLogs = new CapturingLoggerProvider();

        await using (var down = Host(new InMemoryKeyVault { Unavailable = true }, downLogs))
        {
            using var client = down.CreateClient();
            using var response = await client.SendAsync(Transition(orderId, key));
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.DoesNotContain(Reason, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        Assert.Equal(before, await fixture.ReadOrderAsync(orderId));
        Assert.Equal(0, await fixture.CountTransitionReservationsAsync(key));
        Assert.Equal(0L, await ReasonRowCountAsync(orderId));
        downLogs.AssertNoPlaintext(Reason);

        var vault = new InMemoryKeyVault();
        var upLogs = new CapturingLoggerProvider();
        string committed;
        await using (var up = Host(vault, upLogs))
        {
            using var client = up.CreateClient();
            using var response = await client.SendAsync(Transition(orderId, key));
            committed = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, upLogs.Dump());
        }

        var after = await fixture.ReadOrderAsync(orderId);
        Assert.Equal(("CANCELLED", 2, before.StatusEvents + 1), (after.Status, after.Version, after.StatusEvents));
        Assert.Equal(1L, await ReasonRowCountAsync(orderId));

        await using (var stillDown = Host(new InMemoryKeyVault { Unavailable = true }, new CapturingLoggerProvider()))
        {
            using var client = stillDown.CreateClient();
            using var response = await client.SendAsync(Transition(orderId, key));
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(committed, await response.Content.ReadAsStringAsync());
        }

        Assert.Equal(1L, await ReasonRowCountAsync(orderId));
        upLogs.AssertNoPlaintext(Reason);
    }

    [Fact]
    public async Task A_reachable_key_vault_stores_the_reason_under_the_server_chosen_version_and_nowhere_else()
    {
        var orderId = await fixture.SeedOrderAsync("DRAFT", 1, claimWindowSet: false);
        var vault = new InMemoryKeyVault();
        var logs = new CapturingLoggerProvider();
        await using var host = Host(vault, logs);
        using var client = host.CreateClient();

        using var response = await client.SendAsync(Transition(orderId, $"adp001-ord-up-{Guid.NewGuid():N}"));

        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, logs.Dump());
        Assert.DoesNotContain(Reason, body, StringComparison.Ordinal);
        Assert.DoesNotContain("reason", body, StringComparison.OrdinalIgnoreCase);

        await using var connection = new NpgsqlConnection(fixture.Api.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """
            SELECT r.pii_key_version,
                   position(convert_to(@plain,'UTF8') in r.reason_ciphertext),
                   r.order_event_id=e.id AND e.owner_org_id=@org AND NOT (e.payload ? 'reason_redacted'),
                   (SELECT count(*) FROM orders.order_events x
                     WHERE x.owner_org_id=@org AND row_to_json(x)::text LIKE '%'||@plain||'%'),
                   (SELECT count(*) FROM platform.audit_logs a
                     WHERE a.org_id=@org AND row_to_json(a)::text LIKE '%'||@plain||'%'),
                   (SELECT count(*) FROM platform.outbox_events o
                     WHERE o.owner_org_id=@org AND row_to_json(o)::text LIKE '%'||@plain||'%'),
                   (SELECT count(*) FROM platform.idempotency_keys k
                     WHERE k.owner_org_id=@org AND row_to_json(k)::text LIKE '%'||@plain||'%'),
                   (SELECT count(*) FROM platform.audit_logs a
                     WHERE a.entity_id=@order AND a.action='ORDER_STATUS_CHANGED'
                       AND NOT (a.payload_redacted ? 'reason_redacted'))
            FROM orders.order_transition_reasons r
            JOIN orders.order_events e ON e.order_id=r.order_id AND e.aggregate_version=2
            WHERE r.order_id=@order
            """,
            connection);
        command.Parameters.AddWithValue("plain", Reason);
        command.Parameters.AddWithValue("org", OrderTransitionGuardsHttpFixture.TenantId);
        command.Parameters.AddWithValue("order", orderId);
        await using var reader = await command.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal(vault.CurrentVersion, reader.GetString(0));
        Assert.Equal(0, reader.GetInt32(1));
        Assert.True(reader.GetBoolean(2));
        for (var ordinal = 3; ordinal <= 6; ordinal++)
        {
            Assert.Equal(0L, reader.GetInt64(ordinal));
        }

        Assert.Equal(1L, reader.GetInt64(7));
        Assert.False(await reader.ReadAsync());
        logs.AssertNoPlaintext(Reason);
    }

    private async Task<long> ReasonRowCountAsync(Guid orderId)
    {
        await using var connection = new NpgsqlConnection(fixture.Api.AdminConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM orders.order_transition_reasons WHERE order_id=@order", connection);
        command.Parameters.AddWithValue("order", orderId);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    private static HttpRequestMessage Transition(Guid orderId, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/orders/{orderId:D}/transitions")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new
                {
                    target_status = "CANCELLED",
                    reason = Reason,
                    expected_version = 1,
                    metadata = new { },
                }),
                Encoding.UTF8,
                "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", MockIdentityProfiles.ActiveDispatcher);
        request.Headers.Add("X-Organization-Id", OrderTransitionGuardsHttpFixture.TenantId.ToString("D"));
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    private WebApplicationFactory<Program> Host(InMemoryKeyVault vault, CapturingLoggerProvider logs) =>
        fixture.Api.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Orders:PiiProtector"] = "AzureKeyVault",
                ["PiiProtection:AzureKeyVault:KeyId"] = "https://paquetenvia-test.vault.azure.net/keys/pii-envelope",
            }));
            builder.ConfigureLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IPiiKeyWrapClient>();
                services.AddSingleton<IPiiKeyWrapClient>(vault);
            });
        });

    private sealed class InMemoryKeyVault : IPiiKeyWrapClient
    {
        private readonly RSA _rsa = RSA.Create(2048);

        public bool Unavailable { get; init; }

        public string CurrentVersion { get; } = $"akv:pii-envelope/{Guid.NewGuid():N}";

        public Task<string> GetCurrentKeyVersionAsync(CancellationToken cancellationToken) =>
            Unavailable
                ? Task.FromException<string>(new HttpRequestException("Key Vault is unreachable."))
                : Task.FromResult(CurrentVersion);

        public Task<byte[]> WrapKeyAsync(string keyVersion, byte[] dataKey, CancellationToken cancellationToken) =>
            Task.FromResult(_rsa.Encrypt(dataKey, RSAEncryptionPadding.OaepSHA256));

        public Task<byte[]> UnwrapKeyAsync(string keyVersion, byte[] wrappedKey, CancellationToken cancellationToken) =>
            Task.FromResult(_rsa.Decrypt(wrappedKey, RSAEncryptionPadding.OaepSHA256));
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<string> _entries = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _entries);

        public string Dump() => string.Join("\n", _entries.Where(entry => entry.Contains("Error", StringComparison.Ordinal) || entry.Contains("Exception", StringComparison.Ordinal)));

        public void AssertNoPlaintext(string plaintext)
        {
            Assert.NotEmpty(_entries);
            Assert.DoesNotContain(_entries, entry => entry.Contains(plaintext, StringComparison.Ordinal));
            Assert.DoesNotContain(_entries, entry => entry.Contains("Centinela", StringComparison.OrdinalIgnoreCase));
        }

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(string category, ConcurrentQueue<string> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull
            {
                entries.Enqueue($"{category} scope {state}");
                return null;
            }

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                entries.Enqueue($"{category} {logLevel} {formatter(state, exception)} {exception}");
        }
    }
}
