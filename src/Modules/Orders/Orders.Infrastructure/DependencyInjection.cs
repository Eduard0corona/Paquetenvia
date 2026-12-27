using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Orders.Application.Csv;
using Orders.Application.Lifecycle;
using Orders.Application.Orders;
using Orders.Application.Tracking;
using Orders.Infrastructure.Csv;
using Orders.Infrastructure.Lifecycle;
using Orders.Infrastructure.Orders;
using Orders.Infrastructure.Persistence;
using Orders.Infrastructure.Tracking;
using Paqueteria.Application;
using Paqueteria.Application.Auditing;
using Paqueteria.Application.Scheduling;
using Paqueteria.Application.Security;
using Paqueteria.Infrastructure;
using Paqueteria.Infrastructure.Auditing;
using Paqueteria.Infrastructure.Database.Pooling;
using Paqueteria.Infrastructure.Scheduling;
using Paqueteria.Infrastructure.Security.Pii;
using Paqueteria.Infrastructure.Tenancy;
using Paqueteria.Contracts.Tracking;

namespace Orders.Infrastructure;

public static partial class DependencyInjection
{
    public static IServiceCollection AddOrdersInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        services.AddOptions<OrdersOptions>()
            .Bind(configuration.GetSection(OrdersOptions.SectionName))
            .Validate(options => Enum.IsDefined(options.Provider), "Orders:Provider is unsupported.")
            .Validate(options => options.CommandTimeoutSeconds is >= 1 and <= 60,
                "Orders:CommandTimeoutSeconds must be between 1 and 60.")
            .Validate(options => options.PageSize is >= 1 and <= 200,
                "Orders:PageSize must be between 1 and 200.")
            .Validate(options => options.IdempotencyLifetimeMinutes is >= 1 and <= 10_080,
                "Orders:IdempotencyLifetimeMinutes must be between 1 and 10080.")
            .Validate(options => options.PublicIdCollisionRetryCount is >= 1 and <= 10,
                "Orders:PublicIdCollisionRetryCount must be between 1 and 10.")
            .Validate(options => options.ClaimWindowHours is >= 1 and <= 720,
                "Orders:ClaimWindowHours must be between 1 and 720.")
            .Validate(options => options.TransitionMetadataMaximumBytes is >= 256 and <= 16_384,
                "Orders:TransitionMetadataMaximumBytes must be between 256 and 16384.")
            .Validate(options => options.Provider != OrdersProviderKind.PostgreSql ||
                    !string.IsNullOrWhiteSpace(configuration.GetConnectionString("Paqueteria")),
                "Orders:Provider=PostgreSql requires ConnectionStrings:Paqueteria.")
            // ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: the transition reason protector.
            .Validate(options => Enum.IsDefined(options.PiiProtector),
                "Orders:PiiProtector contains an unsupported value.")
            .Validate(options => options.PiiProtector != OrderPiiProtectorKind.Mock ||
                    IsMockProtectorAllowed(environment),
                "The mock order transition reason protector is DEV_SYNTHETIC_ONLY outside Development and " +
                "Testing; it is not a Staging or Production pattern.")
            .Validate(options => options.PiiKeyVersion is not null && PiiKeyVersionPattern().IsMatch(options.PiiKeyVersion),
                "Orders:PiiKeyVersion must be 1 to 64 visible ASCII characters without spaces.")
            .ValidateOnStart();

        // ORD-002 evaluates ASSIGNED and re-delivery with the same DSP-002 policy section.
        services.AddOptions<OrderTransitionDriverEligibilityOptions>()
            .Bind(configuration.GetSection(OrderTransitionDriverEligibilityOptions.SectionName));

        // TRK-002-AUTO-LINK: only Development and Testing may derive links with the synthetic runtime key or build
        // them on an http loopback origin.
        var allowSyntheticLinkKey = environment.IsDevelopment() || environment.IsEnvironment("Testing");
        var baseUrlPolicy = new PublicTrackingBaseUrlPolicy(allowLoopbackHttp: allowSyntheticLinkKey);
        services.AddSingleton(baseUrlPolicy);
        var section = configuration.GetSection(PublicTrackingOptions.SectionName);
        services
            .AddOptions<PublicTrackingOptions>()
            .Bind(section)
            .Validate(options => Enum.IsDefined(options.Provider),
                "PublicTracking:Provider must be Disabled or PostgreSql.")
            .Validate(options => options.CommandTimeoutSeconds is >= 1 and <= 60,
                "PublicTracking:CommandTimeoutSeconds must be between 1 and 60.")
            .Validate(options => options.Provider != PublicTrackingProviderKind.PostgreSql ||
                    baseUrlPolicy.IsValid(options.PublicBaseUrl),
                "PublicTracking:Provider=PostgreSql requires PublicTracking:PublicBaseUrl, an absolute https origin.")
            .Validate(options => options.PublicBaseUrl is null ||
                    baseUrlPolicy.IsValid(options.PublicBaseUrl),
                "PublicTracking:PublicBaseUrl must be an absolute https origin without path, query or fragment.")
            .Validate(options => options.Provider != PublicTrackingProviderKind.PostgreSql ||
                    options.LinkKeys.Count > 0 ||
                    allowSyntheticLinkKey,
                "PublicTracking:LinkKeys is required outside Development and Testing when PublicTracking:Provider=PostgreSql.")
            .Validate(PublicTrackingLinkKeyRing.IsValid,
                "PublicTracking must hold 1 to 8 LinkKeys with versions 1 to 32767, each Base64 of 32 to 128 bytes, and CurrentLinkKeyVersion must be one of them.")
            .Validate(options => options.LookupPermitLimit is >= 1 and <= 1_000,
                "PublicTracking:LookupPermitLimit must be between 1 and 1000.")
            .Validate(options => options.LookupWindowSeconds is >= 1 and <= 300,
                "PublicTracking:LookupWindowSeconds must be between 1 and 300.")
            .Validate(options => AreValidOrigins(options.AllowedOrigins),
                "PublicTracking:AllowedOrigins must contain distinct absolute HTTP(S) origins.")
            .Validate(options => options.Provider != PublicTrackingProviderKind.PostgreSql ||
                    !string.IsNullOrWhiteSpace(configuration.GetConnectionString("Paqueteria")),
                "PublicTracking:Provider=PostgreSql requires ConnectionStrings:Paqueteria.")
            .ValidateOnStart();

        services.AddSingleton<DisabledPublicTrackingProjectionReader>();
        services.AddSingleton<DisabledPublicTrackingTokenService>();
        services.AddSingleton<PublicTrackingTelemetry>();
        services.AddSingleton<IPublicTrackingTelemetry>(serviceProvider =>
            serviceProvider.GetRequiredService<PublicTrackingTelemetry>());
        services.AddScoped<PostgreSqlPublicTrackingProjectionReader>();
        services.AddScoped<PostgreSqlPublicTrackingTokenService>();
        services.AddSingleton(serviceProvider => new PublicTrackingLinkKeyRing(
            serviceProvider.GetRequiredService<IOptions<PublicTrackingOptions>>().Value,
            allowSyntheticLinkKey));
        services.AddSingleton<DisabledOrderTrackingLinkIssuer>();
        services.AddScoped<PostgreSqlOrderTrackingLinkIssuer>();
        services.AddScoped<IOrderTrackingLinkIssuer>(serviceProvider =>
            serviceProvider.GetRequiredService<IOptions<PublicTrackingOptions>>().Value.Provider switch
            {
                PublicTrackingProviderKind.PostgreSql =>
                    serviceProvider.GetRequiredService<PostgreSqlOrderTrackingLinkIssuer>(),
                _ => serviceProvider.GetRequiredService<DisabledOrderTrackingLinkIssuer>(),
            });
        services.TryAddSingleton<TrackingTokenHasher>();
        // SCL-007: the API's one paqueteria_app pool, shared with every other API module.
        services.AddRuntimeDataSource(configuration, RuntimeDatabaseRole.Application);
        services.TryAddScoped<TenantDatabaseExecutionState>();
        services.TryAddScoped<TenantTransactionGuardInterceptor>();
        services.TryAddScoped<TenantSaveChangesGuardInterceptor>();
        services.AddDbContext<OrdersDbContext>((serviceProvider, dbOptions) =>
        {
            var ordersOptions = serviceProvider.GetRequiredService<IOptions<OrdersOptions>>().Value;
            dbOptions.UseNpgsql(
                    serviceProvider.GetRuntimeDataSource(RuntimeDatabaseRole.Application),
                    postgres =>
                    {
                        postgres.CommandTimeout(ordersOptions.CommandTimeoutSeconds);
                        postgres.MigrationsAssembly(typeof(OrdersDbContext).Assembly.FullName);
                        postgres.MigrationsHistoryTable("__ef_migrations_history_orders", "platform");
                        postgres.EnableRetryOnFailure();
                    })
                .AddInterceptors(
                    serviceProvider.GetRequiredService<TenantTransactionGuardInterceptor>(),
                    serviceProvider.GetRequiredService<TenantSaveChangesGuardInterceptor>());
        });
        services.AddScoped<TenantTransactionContext<OrdersDbContext>>();
        // ORD-AUTO-CLOSE-2026-10-10: the API runs every ORD-002 transition as paqueteria_app.
        services.AddScoped<ITenantTransactionRunner<OrdersDbContext>>(serviceProvider =>
            serviceProvider.GetRequiredService<TenantTransactionContext<OrdersDbContext>>());
        services.TryAddSingleton<IClock, SystemClock>();
        services.AddOfflineOperationAgePolicy(configuration);
        services.TryAddSingleton<IAuditPayloadRedactor, AuditPayloadRedactor>();
        services.TryAddScoped<IAppendOnlyAuditWriter, PostgreSqlAppendOnlyAuditWriter>();
        services.TryAddSingleton<IOrderPublicIdGenerator, CryptographicOrderPublicIdGenerator>();
        services.TryAddSingleton<IOrderCreationFailureInjector, NoOpOrderCreationFailureInjector>();
        services.TryAddSingleton<IOrderTransitionFailureInjector, NoOpOrderTransitionFailureInjector>();
        services.TryAddSingleton<IOrderTransitionAuthorizer, OrderTransitionAuthorizer>();
        AddOrderTransitionGuardRegistry(services);
        services.TryAddScoped<IOrderTransitionAuthorizationReader, PostgreSqlOrderTransitionAuthorizationReader>();
        services.TryAddScoped<IOrderTransitionReplayAuthorizationReader,
            PostgreSqlOrderTransitionReplayAuthorizationReader>();
        services.TryAddScoped<IOrderQuoteAcceptanceGuardReader, PostgreSqlOrderQuoteAcceptanceGuardReader>();
        services.TryAddScoped<IOrderAssignmentGuardReader, PostgreSqlOrderAssignmentGuardReader>();
        services.TryAddScoped<IOrderProofGuardReader, PostgreSqlOrderProofGuardReader>();
        services.TryAddScoped<IOrderCustodyGuardReader, PostgreSqlOrderCustodyGuardReader>();
        services.TryAddScoped<IOrderIncidentGuardReader, PostgreSqlOrderIncidentGuardReader>();
        services.TryAddScoped<IOrderCodGuardReader, PostgreSqlOrderCodGuardReader>();
        services.AddSingleton<DisabledOrderTransitionReasonProtector>();
        services.AddSingleton(serviceProvider => new DeterministicMockOrderTransitionReasonProtector(
            serviceProvider.GetRequiredService<IOptions<OrdersOptions>>().Value.PiiKeyVersion));
        // ADP-001: registered lazily; nothing Azure-related is built unless Orders:PiiProtector=AzureKeyVault.
        services.AddAzureKeyVaultPiiProtection(
            configuration,
            serviceProvider => serviceProvider.GetRequiredService<IOptions<OrdersOptions>>().Value.PiiProtector ==
                OrderPiiProtectorKind.AzureKeyVault);
        services.AddSingleton<AzureKeyVaultOrderTransitionReasonProtector>();
        // Unconfigured means unprotected, and unprotected means ORD-002 refuses to persist a typed reason at all, so
        // the absent setting fails closed instead of writing plaintext. A DRIVER code never reaches the protector.
        services.AddScoped<IOrderTransitionReasonProtector>(serviceProvider =>
            serviceProvider.GetRequiredService<IOptions<OrdersOptions>>().Value.PiiProtector switch
            {
                OrderPiiProtectorKind.Mock =>
                    serviceProvider.GetRequiredService<DeterministicMockOrderTransitionReasonProtector>(),
                OrderPiiProtectorKind.AzureKeyVault =>
                    serviceProvider.GetRequiredService<AzureKeyVaultOrderTransitionReasonProtector>(),
                _ => serviceProvider.GetRequiredService<DisabledOrderTransitionReasonProtector>(),
            });
        services.AddSingleton<DisabledOrderService>();
        services.AddSingleton<DisabledOrderTransitionService>();
        services.AddScoped<QuoteSnapshotToOrderCoordinator>();
        services.AddScoped<PostgreSqlOrderTransitionService>();
        services.AddScoped<IOrderService>(serviceProvider =>
            serviceProvider.GetRequiredService<IOptions<OrdersOptions>>().Value.Provider switch
            {
                OrdersProviderKind.PostgreSql =>
                    serviceProvider.GetRequiredService<QuoteSnapshotToOrderCoordinator>(),
                _ => serviceProvider.GetRequiredService<DisabledOrderService>(),
            });
        services.AddSingleton<DisabledCsvOrderImportBatchIdempotencyStore>();
        services.AddScoped<PostgreSqlCsvOrderImportBatchIdempotencyStore>();
        services.AddScoped<ICsvOrderImportBatchIdempotencyStore>(serviceProvider =>
            serviceProvider.GetRequiredService<IOptions<OrdersOptions>>().Value.Provider switch
            {
                OrdersProviderKind.PostgreSql =>
                    serviceProvider.GetRequiredService<PostgreSqlCsvOrderImportBatchIdempotencyStore>(),
                _ => serviceProvider.GetRequiredService<DisabledCsvOrderImportBatchIdempotencyStore>(),
            });
        services.AddScoped<ICsvOrderImportCommitService>(serviceProvider =>
            new CsvOrderImportCommitService(
                serviceProvider.GetRequiredService<IOrderService>(),
                serviceProvider.GetRequiredService<ICsvOrderImportBatchIdempotencyStore>()));
        services.AddScoped<IOrderTransitionService>(serviceProvider =>
            serviceProvider.GetRequiredService<IOptions<OrdersOptions>>().Value.Provider switch
            {
                OrdersProviderKind.PostgreSql =>
                    serviceProvider.GetRequiredService<PostgreSqlOrderTransitionService>(),
                _ => serviceProvider.GetRequiredService<DisabledOrderTransitionService>(),
            });
        services.AddScoped<IPublicTrackingProjectionReader>(serviceProvider =>
            serviceProvider.GetRequiredService<IOptions<PublicTrackingOptions>>().Value.Provider switch
            {
                PublicTrackingProviderKind.PostgreSql => serviceProvider.GetRequiredService<PostgreSqlPublicTrackingProjectionReader>(),
                _ => serviceProvider.GetRequiredService<DisabledPublicTrackingProjectionReader>(),
            });
        services.AddScoped<IPublicTrackingTokenService>(serviceProvider =>
            serviceProvider.GetRequiredService<IOptions<PublicTrackingOptions>>().Value.Provider switch
            {
                PublicTrackingProviderKind.PostgreSql =>
                    serviceProvider.GetRequiredService<PostgreSqlPublicTrackingTokenService>(),
                _ => serviceProvider.GetRequiredService<DisabledPublicTrackingTokenService>(),
            });

        return services;
    }

    /// <summary>
    /// LIF-001/ADR-034 Worker composition: the claim-window finalization job behind
    /// <see cref="IJobScheduler"/>. It stays idle unless <c>Orders:ClaimWindowFinalization:Enabled</c>.
    /// </summary>
    public static IServiceCollection AddOrdersClaimWindowFinalization(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<ClaimWindowFinalizationOptions>()
            .Bind(configuration.GetSection(ClaimWindowFinalizationOptions.SectionName))
            .Validate(ClaimWindowFinalizationOptions.IsValid,
                "Orders:ClaimWindowFinalization contains an invalid bounded option.")
            .Validate(options => !options.Enabled ||
                    !string.IsNullOrWhiteSpace(configuration.GetConnectionString(
                        ClaimWindowFinalizationOptions.WorkerConnectionStringName)),
                "Orders:ClaimWindowFinalization:Enabled requires ConnectionStrings:PaqueteriaWorker.")
            .ValidateOnStart();
        services.AddRuntimeDataSource(configuration, RuntimeDatabaseRole.Worker);
        services.TryAddSingleton<OrdersWorkerDataSource>();
        services.AddSingleton<IExpiredClaimWindowFinalizer>(serviceProvider =>
        {
            var worker = serviceProvider.GetRequiredService<OrdersWorkerDataSource>();
            return new PostgreSqlExpiredClaimWindowFinalizer(() => worker.DataSource);
        });
        services.AddSingleton<ClaimWindowFinalizationCycle>();
        services.AddSingleton<ClaimWindowFinalizationTelemetry>();
        services.AddSingleton<ClaimWindowFinalizationJob>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IJobScheduler, PeriodicJobScheduler>();
        services.AddHostedService<ClaimWindowFinalizationHostedService>();
        services.AddHealthChecks().AddCheck<ClaimWindowFinalizationHealthCheck>(
            "orders_claim_window_finalization",
            tags: ["ready"]);
        return services;
    }

    /// <summary>
    /// ORD-AUTO-CLOSE-2026-10-10 Worker composition: the automatic close of DELIVERED orders whose CLOSED guards hold,
    /// behind <see cref="IJobScheduler"/>. It stays idle unless <c>Orders:AutoClose:Enabled</c>. The ORD-002
    /// transition service is composed here with the Worker credential (<c>paqueteria_worker</c>, NOBYPASSRLS) and is
    /// reachable only as <see cref="IOrderSystemTransitionService"/>, which allows DELIVERED -> CLOSED and nothing else.
    /// </summary>
    public static IServiceCollection AddOrdersAutoClose(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        services.AddOptions<OrderAutoCloseOptions>()
            .Bind(configuration.GetSection(OrderAutoCloseOptions.SectionName))
            .Validate(OrderAutoCloseOptions.IsValid, "Orders:AutoClose contains an invalid bounded option.")
            .Validate(options => !options.Enabled ||
                    !string.IsNullOrWhiteSpace(configuration.GetConnectionString(
                        OrderAutoCloseOptions.WorkerConnectionStringName)),
                "Orders:AutoClose:Enabled requires ConnectionStrings:PaqueteriaWorker.")
            .ValidateOnStart();

        // The transition reads these settings exactly as the API does (command timeout, idempotency lifetime,
        // metadata bound); the API-only provider switch is not consulted by the Worker.
        services.AddOptions<OrdersOptions>()
            .Bind(configuration.GetSection(OrdersOptions.SectionName))
            .Validate(options => options.CommandTimeoutSeconds is >= 1 and <= 60,
                "Orders:CommandTimeoutSeconds must be between 1 and 60.")
            .Validate(options => options.IdempotencyLifetimeMinutes is >= 1 and <= 10_080,
                "Orders:IdempotencyLifetimeMinutes must be between 1 and 10080.")
            .Validate(options => options.ClaimWindowHours is >= 1 and <= 720,
                "Orders:ClaimWindowHours must be between 1 and 720.")
            .Validate(options => options.TransitionMetadataMaximumBytes is >= 256 and <= 16_384,
                "Orders:TransitionMetadataMaximumBytes must be between 256 and 16384.");
        services.AddOptions<OrderTransitionDriverEligibilityOptions>()
            .Bind(configuration.GetSection(OrderTransitionDriverEligibilityOptions.SectionName));

        services.AddRuntimeDataSource(configuration, RuntimeDatabaseRole.Worker);
        services.TryAddSingleton<OrdersWorkerDataSource>();
        services.TryAddScoped<TenantDatabaseExecutionState>();
        services.TryAddScoped<TenantTransactionGuardInterceptor>();
        services.TryAddScoped<TenantSaveChangesGuardInterceptor>();
        services.AddDbContext<OrdersDbContext>((serviceProvider, dbOptions) =>
        {
            var ordersOptions = serviceProvider.GetRequiredService<IOptions<OrdersOptions>>().Value;
            dbOptions.UseNpgsql(
                    serviceProvider.GetRequiredService<OrdersWorkerDataSource>().DataSource,
                    postgres =>
                    {
                        postgres.CommandTimeout(ordersOptions.CommandTimeoutSeconds);
                        postgres.EnableRetryOnFailure();
                    })
                .AddInterceptors(
                    serviceProvider.GetRequiredService<TenantTransactionGuardInterceptor>(),
                    serviceProvider.GetRequiredService<TenantSaveChangesGuardInterceptor>());
        });
        services.TryAddScoped<WorkerTenantTransactionContext<OrdersDbContext>>();
        services.TryAddScoped<ITenantTransactionRunner<OrdersDbContext>>(serviceProvider =>
            serviceProvider.GetRequiredService<WorkerTenantTransactionContext<OrdersDbContext>>());

        services.TryAddSingleton<IClock, SystemClock>();
        services.TryAddSingleton<IAuditPayloadRedactor, AuditPayloadRedactor>();
        services.TryAddScoped<IAppendOnlyAuditWriter, PostgreSqlAppendOnlyAuditWriter>();
        services.TryAddSingleton<IOrderTransitionFailureInjector, NoOpOrderTransitionFailureInjector>();
        services.TryAddSingleton<IOrderTransitionAuthorizer, OrderTransitionAuthorizer>();
        AddOrderTransitionGuardRegistry(services);
        services.TryAddScoped<IOrderTransitionAuthorizationReader, PostgreSqlOrderTransitionAuthorizationReader>();
        services.TryAddScoped<IOrderTransitionReplayAuthorizationReader,
            PostgreSqlOrderTransitionReplayAuthorizationReader>();
        services.TryAddScoped<IOrderQuoteAcceptanceGuardReader, PostgreSqlOrderQuoteAcceptanceGuardReader>();
        services.TryAddScoped<IOrderAssignmentGuardReader, PostgreSqlOrderAssignmentGuardReader>();
        services.TryAddScoped<IOrderProofGuardReader, PostgreSqlOrderProofGuardReader>();
        services.TryAddScoped<IOrderCustodyGuardReader, PostgreSqlOrderCustodyGuardReader>();
        services.TryAddScoped<IOrderIncidentGuardReader, PostgreSqlOrderIncidentGuardReader>();
        services.TryAddScoped<IOrderCodGuardReader, PostgreSqlOrderCodGuardReader>();
        // ORDER-TRANSITION-REASON-ERASABLE-2026-12-26: the system actor writes only the fixed automatic close text and
        // never protects a reason, so the Worker composes no protector that could reach Key Vault.
        services.TryAddSingleton<IOrderTransitionReasonProtector, DisabledOrderTransitionReasonProtector>();
        services.TryAddScoped<PostgreSqlOrderTransitionService>();
        services.TryAddScoped<IOrderSystemTransitionService>(serviceProvider =>
            serviceProvider.GetRequiredService<PostgreSqlOrderTransitionService>());

        services.AddSingleton<IOrderAutoCloseOwnerDiscovery>(serviceProvider =>
        {
            var worker = serviceProvider.GetRequiredService<OrdersWorkerDataSource>();
            return new PostgreSqlOrderAutoCloseOwnerDiscovery(() => worker.DataSource);
        });
        services.AddSingleton<IOrderAutoCloseCandidateReader, PostgreSqlOrderAutoCloseCandidateReader>();
        services.AddSingleton<IOrderAutoCloseAttempter, OrderAutoCloseAttempter>();
        services.AddSingleton<OrderAutoCloseCycle>();
        services.AddSingleton<OrderAutoCloseTelemetry>();
        services.AddSingleton<OrderAutoCloseJob>();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IJobScheduler, PeriodicJobScheduler>();
        services.AddHostedService<OrderAutoCloseHostedService>();
        services.AddHealthChecks().AddCheck<OrderAutoCloseHealthCheck>(
            "orders_auto_close",
            tags: ["ready"]);
        return services;
    }

    /// <summary>
    /// ORD-002-API-GUARD-REGISTRY: the one registration of the AI-04 guards for both Orders compositions (the API's
    /// <see cref="AddOrdersInfrastructure"/> and the Worker's <see cref="AddOrdersAutoClose"/>). The explicit factory
    /// builds the AI-04 defaults whatever constructors the registry exposes; Dispatch, which may not reference this
    /// module's infrastructure, registers the same factory.
    /// </summary>
    private static void AddOrderTransitionGuardRegistry(IServiceCollection services) =>
        services.TryAddSingleton(static _ => new OrderTransitionGuardRegistry());

    private static bool IsMockProtectorAllowed(IHostEnvironment environment) =>
        environment.IsDevelopment() ||
        environment.IsEnvironment("Testing") ||
        SyntheticEnvironmentPolicy.IsDevSynthetic(environment.EnvironmentName);

    /// <summary>The AI-06 <c>pii_key_version</c> character class, bounded to the 64 characters a label needs.</summary>
    [GeneratedRegex("^[!-~]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex PiiKeyVersionPattern();

    private static bool AreValidOrigins(IReadOnlyCollection<string>? origins)
    {
        if (origins is null ||
            origins.Count != origins.Distinct(StringComparer.OrdinalIgnoreCase).Count())
        {
            return false;
        }

        return origins.All(static origin =>
            !origin.Contains('*', StringComparison.Ordinal) &&
            Uri.TryCreate(origin, UriKind.Absolute, out var uri) &&
            uri.Scheme is "http" or "https" &&
            string.IsNullOrEmpty(uri.UserInfo) &&
            uri.AbsolutePath == "/" &&
            string.IsNullOrEmpty(uri.Query) &&
            string.IsNullOrEmpty(uri.Fragment));
    }
}
