using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Orders.Application.Orders;
using Orders.Domain;
using Orders.Infrastructure;
using Orders.Infrastructure.Orders;
using Paqueteria.Infrastructure.Security.Pii;
using Paqueteria.UnitTests.Security;

namespace Paqueteria.UnitTests.Orders;

/// <summary>
/// ORDER-TRANSITION-REASON-ERASABLE-2026-12-26 (AI-08 OPS-006 part G): a DRIVER sends exactly the fixed code of its
/// edge and nothing protects it; every other user's reason is sealed under purpose <c>orders.transition_reason</c>,
/// bound to the owner organization and the event id; the protector is disabled until a deployment selects one, the
/// synthetic one is refused outside a synthetic environment, and a Key Vault failure never degrades to plaintext.
/// </summary>
public sealed class OrderTransitionReasonTests
{
    private const string PiiKeyId = "https://paquetenvia-test.vault.azure.net/keys/pii-envelope";
    private const string Reason = "Confirmada por teléfono con la tienda sintética.";
    private static readonly Guid Owner = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherOwner = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private static readonly Guid EventId = Guid.Parse("77777777-7777-7777-7777-777777777777");
    private static readonly OrderTransitionReasonBinding Binding = new(Owner, EventId);

    [Fact]
    public void Every_driver_edge_of_the_authorizer_has_exactly_one_code_and_no_other_edge_has_one()
    {
        var authorizer = new OrderTransitionAuthorizer();
        var driverEdges = Enum.GetValues<OrderStatus>()
            .SelectMany(source => Enum.GetValues<OrderStatus>().Select(target => (Source: source, Target: target)))
            .Where(edge => authorizer.IsAuthorized(new OrderTransitionAuthorizationContext(
                "DRIVER", edge.Source, edge.Target, MfaSatisfied: false, HasMatchingDriverAssignment: true)))
            .Order()
            .ToArray();

        Assert.Equal(14, driverEdges.Length);
        Assert.Equal(driverEdges, OrderTransitionDriverReasonCodes.Codes.Keys.Order());
        Assert.All(OrderTransitionDriverReasonCodes.Codes.Values, code => Assert.Matches("^DRIVER_[A-Z_]{1,57}$", code));
        // The cash collection changes no status and is never a status change reason.
        Assert.DoesNotContain("DRIVER_COD_COLLECTED", OrderTransitionDriverReasonCodes.Codes.Values);
        // Return starts share one code; every other edge has its own.
        Assert.Equal(12, OrderTransitionDriverReasonCodes.Codes.Values.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(
            3,
            OrderTransitionDriverReasonCodes.Codes.Count(pair => pair.Value == "DRIVER_RETURN_STARTED" &&
                                                                 pair.Key.Target == OrderStatus.Returning));
    }

    [Theory]
    [InlineData(OrderStatus.Assigned, OrderStatus.AtPickup, "DRIVER_CHECK_IN", true)]
    [InlineData(OrderStatus.Delivering, OrderStatus.Delivered, "DRIVER_DELIVERY_CONFIRMED", true)]
    [InlineData(OrderStatus.FailedAttempt, OrderStatus.Returning, "DRIVER_RETURN_STARTED", true)]
    // Another edge's code, a case or whitespace variant, the cash collection code and free text are all refused.
    [InlineData(OrderStatus.Assigned, OrderStatus.AtPickup, "DRIVER_DELIVERY_CONFIRMED", false)]
    [InlineData(OrderStatus.Assigned, OrderStatus.AtPickup, "driver_check_in", false)]
    [InlineData(OrderStatus.Assigned, OrderStatus.AtPickup, " DRIVER_CHECK_IN", false)]
    [InlineData(OrderStatus.Assigned, OrderStatus.AtPickup, "DRIVER_CHECK_IN ", false)]
    [InlineData(OrderStatus.Delivering, OrderStatus.Delivered, "DRIVER_COD_COLLECTED", false)]
    [InlineData(OrderStatus.Delivering, OrderStatus.Delivered, "Entregado a la persona sintética", false)]
    [InlineData(OrderStatus.Assigned, OrderStatus.AtPickup, "", false)]
    [InlineData(OrderStatus.Assigned, OrderStatus.AtPickup, null, false)]
    // An edge a DRIVER never takes has no code at all.
    [InlineData(OrderStatus.Draft, OrderStatus.Confirmed, "DRIVER_CHECK_IN", false)]
    public void Only_the_exact_code_of_the_edge_is_expected(OrderStatus source, OrderStatus target, string? reason, bool expected) =>
        Assert.Equal(expected, OrderTransitionDriverReasonCodes.IsExpected(source, target, reason));

    [Theory]
    [InlineData(false, "DRIVER", OrderTransitionReasonHandling.FixedText)]
    [InlineData(true, null, OrderTransitionReasonHandling.FixedText)]
    [InlineData(false, "DISPATCHER", OrderTransitionReasonHandling.Protected)]
    [InlineData(false, "PLATFORM_ADMIN", OrderTransitionReasonHandling.Protected)]
    // A role is compared exactly; a variant is not a DRIVER and gets no code exemption.
    [InlineData(false, "driver", OrderTransitionReasonHandling.Protected)]
    public void Only_a_driver_and_the_system_actor_keep_a_fixed_text(bool systemActor, string? role, OrderTransitionReasonHandling expected)
    {
        Assert.Equal(expected, OrderTransitionReasonPolicy.HandlingFor(systemActor, role));
        Assert.Equal(role == "DRIVER", OrderTransitionReasonPolicy.RequiresDriverCode(role));
    }

    [Fact]
    public async Task The_disabled_protector_refuses_every_reason()
    {
        await Assert.ThrowsAsync<OrderTransitionReasonProtectionUnavailableException>(() =>
            new DisabledOrderTransitionReasonProtector().ProtectAsync(Binding, Reason, CancellationToken.None));
    }

    [Fact]
    public async Task The_synthetic_protector_is_a_one_way_transform_of_the_binding_key_version_and_reason()
    {
        var protector = new DeterministicMockOrderTransitionReasonProtector();
        var result = await protector.ProtectAsync(Binding, Reason, CancellationToken.None);

        Assert.Equal(Binding, result.Binding);
        Assert.Equal("ord002-v1", result.KeyVersion);
        Assert.Equal(
            SHA256.HashData(Encoding.UTF8.GetBytes(
                $"ORD-002-MOCK-TRANSITION-REASON\0ord002-v1\0{Owner:D}\0{EventId:D}\0{Reason}")),
            result.Ciphertext);
        Assert.Equal(DeterministicMockOrderTransitionReasonProtector.Protect(Binding, Reason, "ord002-v1"), result.Ciphertext);
        // Another event, another owner or another key version never yields the same bytes.
        Assert.NotEqual(result.Ciphertext, DeterministicMockOrderTransitionReasonProtector.Protect(new(Owner, Guid.NewGuid()), Reason, "ord002-v1"));
        Assert.NotEqual(result.Ciphertext, DeterministicMockOrderTransitionReasonProtector.Protect(new(OtherOwner, EventId), Reason, "ord002-v1"));
        Assert.NotEqual(result.Ciphertext, DeterministicMockOrderTransitionReasonProtector.Protect(Binding, Reason, "ord002-v2"));
        // 32 bytes: inside the 16 to 4096 bytes order_transition_reasons_ciphertext_check admits.
        Assert.InRange(result.Ciphertext.Length, 16, 4096);
        Assert.DoesNotContain(Reason, Encoding.UTF8.GetString(result.Ciphertext), StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_key_vault_protector_seals_under_its_own_purpose_bound_to_the_owner_and_the_event()
    {
        var vault = new FakePiiKeyVault();
        var envelope = new PiiEnvelopeProtector(vault);
        Assert.Equal("orders.transition_reason", AzureKeyVaultOrderTransitionReasonProtector.Purpose);

        var result = await new AzureKeyVaultOrderTransitionReasonProtector(envelope)
            .ProtectAsync(Binding, Reason, CancellationToken.None);

        Assert.Equal(Binding, result.Binding);
        Assert.Equal(vault.CurrentVersion, result.KeyVersion);
        Assert.NotEqual("ord002-v1", result.KeyVersion);
        Assert.Equal(
            Reason,
            await envelope.UnprotectAsync(new PiiBinding(Owner, EventId), AzureKeyVaultOrderTransitionReasonProtector.Purpose, result.Ciphertext, result.KeyVersion, default));
        // Relocated to another event, another owner or another purpose, the ciphertext fails authentication.
        await Assert.ThrowsAsync<PiiCiphertextRejectedException>(() =>
            envelope.UnprotectAsync(new PiiBinding(Owner, Guid.NewGuid()), AzureKeyVaultOrderTransitionReasonProtector.Purpose, result.Ciphertext, result.KeyVersion, default));
        await Assert.ThrowsAsync<PiiCiphertextRejectedException>(() =>
            envelope.UnprotectAsync(new PiiBinding(OtherOwner, EventId), AzureKeyVaultOrderTransitionReasonProtector.Purpose, result.Ciphertext, result.KeyVersion, default));
        await Assert.ThrowsAsync<PiiCiphertextRejectedException>(() =>
            envelope.UnprotectAsync(new PiiBinding(Owner, EventId), "incidents.resolution_reason", result.Ciphertext, result.KeyVersion, default));
        Assert.True(result.Ciphertext.AsSpan().IndexOf(Encoding.UTF8.GetBytes(Reason)) < 0);

        // Inside the 16 to 4096 bytes the table admits, even for the longest reason the API accepts.
        var longest = await new AzureKeyVaultOrderTransitionReasonProtector(envelope).ProtectAsync(
            Binding, new string('\u00f1', OrderTransitionInputPolicy.MaximumReasonLength), CancellationToken.None);
        Assert.InRange(result.Ciphertext.Length, 16, 4096);
        Assert.InRange(longest.Ciphertext.Length, 16, 4096);
    }

    [Theory]
    [InlineData(FakePiiKeyVault.Failure.CurrentVersion)]
    [InlineData(FakePiiKeyVault.Failure.Wrap)]
    public async Task A_key_vault_failure_becomes_the_unavailable_exception_without_the_reason(FakePiiKeyVault.Failure failure)
    {
        var envelope = new PiiEnvelopeProtector(new FakePiiKeyVault { FailOn = failure });

        var exception = await Assert.ThrowsAsync<OrderTransitionReasonProtectionUnavailableException>(() =>
            new AzureKeyVaultOrderTransitionReasonProtector(envelope).ProtectAsync(Binding, Reason, CancellationToken.None));
        Assert.DoesNotContain(Reason, exception.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_cancelled_request_stays_a_cancellation()
    {
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new AzureKeyVaultOrderTransitionReasonProtector(new PiiEnvelopeProtector(new FakePiiKeyVault()))
                .ProtectAsync(Binding, Reason, cancellation.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new DeterministicMockOrderTransitionReasonProtector().ProtectAsync(Binding, Reason, cancellation.Token));
    }

    [Fact]
    public async Task An_unconfigured_api_protects_nothing_and_never_touches_key_vault()
    {
        var untouched = new FakePiiKeyVault { FailOn = FakePiiKeyVault.Failure.CurrentVersion };
        await using var provider = Build([], "Production", untouched);

        Assert.Equal(OrderPiiProtectorKind.Disabled, provider.GetRequiredService<IOptions<OrdersOptions>>().Value.PiiProtector);
        await using var scope = provider.CreateAsyncScope();
        Assert.IsType<DisabledOrderTransitionReasonProtector>(
            scope.ServiceProvider.GetRequiredService<IOrderTransitionReasonProtector>());
        Assert.Empty(untouched.WrappedKeys);
    }

    [Fact]
    public async Task The_api_selects_key_vault_or_the_synthetic_protector_only_by_configuration()
    {
        await using (var keyVault = Build(
            new()
            {
                ["Orders:PiiProtector"] = "AzureKeyVault",
                ["PiiProtection:AzureKeyVault:KeyId"] = PiiKeyId,
            },
            "Production",
            new FakePiiKeyVault()))
        {
            await using var scope = keyVault.CreateAsyncScope();
            Assert.IsType<AzureKeyVaultOrderTransitionReasonProtector>(
                scope.ServiceProvider.GetRequiredService<IOrderTransitionReasonProtector>());
            Assert.IsType<FakePiiKeyVault>(keyVault.GetRequiredService<IPiiKeyWrapClient>());
        }

        await using var synthetic = Build(
            new()
            {
                ["Orders:PiiProtector"] = "Mock",
                ["Orders:PiiKeyVersion"] = "ord002-v7",
            },
            "Development");
        await using var syntheticScope = synthetic.CreateAsyncScope();
        var mock = Assert.IsType<DeterministicMockOrderTransitionReasonProtector>(
            syntheticScope.ServiceProvider.GetRequiredService<IOrderTransitionReasonProtector>());
        Assert.Equal("ord002-v7", mock.KeyVersion);
    }

    [Fact]
    public async Task The_synthetic_protector_is_refused_outside_a_synthetic_environment()
    {
        await using var provider = Build(new() { ["Orders:PiiProtector"] = "Mock" }, "Production");
        var failure = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<OrdersOptions>>().Value);
        Assert.Contains("DEV_SYNTHETIC_ONLY", string.Join(' ', failure.Failures), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Orders:PiiKeyVersion", "")]
    [InlineData("Orders:PiiKeyVersion", "ord002 v1")]
    [InlineData("Orders:PiiKeyVersion", "ord002-v1\u00f1")]
    [InlineData("Orders:PiiKeyVersion", "a01234567890123456789012345678901234567890123456789012345678901234")]
    [InlineData("Orders:PiiProtector", "Plaintext")]
    public async Task An_invalid_protector_setting_fails_closed(string key, string value)
    {
        await using var provider = Build(new() { [key] = value }, "Testing");
        Assert.ThrowsAny<Exception>(() => provider.GetRequiredService<IOptions<OrdersOptions>>().Value);
    }

    private static ServiceProvider Build(
        Dictionary<string, string?> settings,
        string environment,
        IPiiKeyWrapClient? keyWrapClient = null)
    {
        settings["ConnectionStrings:Paqueteria"] =
            "Host=127.0.0.1;Port=1;Database=unused;Username=unused;Password=unused;Timeout=1;Pooling=false";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        if (keyWrapClient is not null)
        {
            services.AddSingleton(keyWrapClient);
        }

        services.AddOrdersInfrastructure(configuration, new FixedEnvironment(environment));
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private sealed class FixedEnvironment(string name) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = nameof(OrderTransitionReasonTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
