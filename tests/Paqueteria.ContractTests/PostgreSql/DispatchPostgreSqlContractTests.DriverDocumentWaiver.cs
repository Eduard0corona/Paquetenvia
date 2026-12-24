using Dispatch.Application.Assignments;
using Dispatch.Application.ExternalOffers;
using Dispatch.Infrastructure;
using Dispatch.Infrastructure.Assignments;
using Drivers.Application.Eligibility;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orders.Application.Orders;
using Orders.Infrastructure.Orders;
using Paqueteria.ContractTests.PostgreSql.Fixtures;

namespace Paqueteria.ContractTests.PostgreSql;

/// <summary>
/// DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24 (U1 "Sin documentos en piloto") on real PostgreSQL as the NOBYPASSRLS runtime
/// role: with <c>Drivers:Eligibility:WaiveDocumentsForBusinessOwnDrivers</c> on, an OWN driver of a BUSINESS organization
/// without any document is eligible in the dispatcher's picker and in assignDriver, and the DSP-002 result line says the
/// documents were waived, and the ORD-002 guards of the assigned order read the driver as eligible. The same driver in
/// a PLATFORM or ALLY organization, the same driver with the waiver off, and every EXT-001 external driver keep
/// REQUIRED_DOCUMENT_MISSING. The organization type is the stored one the reader
/// takes from the driver's organization row.
/// </summary>
public sealed partial class DispatchPostgreSqlContractTests
{
    [PostgreSqlContractFact]
    public async Task Document_waiver_covers_only_OWN_drivers_of_a_business_in_the_picker_and_assignDriver()
    {
        await using var scenario = await DispatchScenario.CreateAsync(fixture);
        var waived = WaivedEligibilityOptions();
        try
        {
            // The pilot neither requires nor records documents: the driver has none.
            await scenario.ExecuteAdminAsync(
                "DELETE FROM drivers.driver_documents WHERE driver_id=@driver",
                P("driver", scenario.DriverId));

            // Waiver off (the default): the documents are still required.
            Assert.Equal(["REQUIRED_DOCUMENT_MISSING"], await PickerReasonsAsync(scenario));
            await Assert.ThrowsAsync<AssignmentConflictException>(() =>
                CreateAssignmentService(fixture.AppDataSource).CreateOwnDriverAssignmentAsync(Command(scenario), default));

            // The reader carries the stored organization type of the driver's organization.
            Assert.Equal(DriverOrganizationTypes.Business, (await ReadOwnSnapshotAsync(scenario)).OrganizationType);

            // Waiver on: an OWN driver of the BUSINESS organization is eligible without documents.
            Assert.Empty(await PickerReasonsAsync(scenario, waived));

            // A driver of the PLATFORM organization or of an ALLY keeps the document checks with the waiver on.
            foreach (var organizationType in new[] { DriverOrganizationTypes.Platform, DriverOrganizationTypes.Ally })
            {
                await SetOrganizationTypeAsync(scenario, organizationType);
                Assert.Equal(organizationType, (await ReadOwnSnapshotAsync(scenario)).OrganizationType);
                Assert.Equal(["REQUIRED_DOCUMENT_MISSING"], await PickerReasonsAsync(scenario, waived));
                var refused = await Assert.ThrowsAsync<AssignmentConflictException>(() =>
                    CreateAssignmentService(fixture.AppDataSource, eligibility: waived)
                        .CreateOwnDriverAssignmentAsync(Command(scenario), default));
                Assert.Equal(AssignmentConflictCode.DriverIneligible, refused.Code);
                Assert.Equal(0L, await CountAssignmentsAsync(scenario.OrderId));
            }

            await SetOrganizationTypeAsync(scenario, DriverOrganizationTypes.Business);

            // Every other check stays: a suspended driver is refused with the waiver on.
            await scenario.ExecuteAdminAsync(
                "UPDATE drivers.driver_profiles SET status='SUSPENDED' WHERE id=@driver",
                P("driver", scenario.DriverId));
            Assert.Equal(["DRIVER_STATUS_NOT_ACTIVE"], await PickerReasonsAsync(scenario, waived));
            await scenario.ExecuteAdminAsync(
                "UPDATE drivers.driver_profiles SET status='ACTIVE' WHERE id=@driver",
                P("driver", scenario.DriverId));

            var logger = new CapturingLogger<PostgreSqlAssignmentToOrderCoordinator>();
            var created = await CreateAssignmentService(fixture.AppDataSource, eligibility: waived, logger: logger)
                .CreateOwnDriverAssignmentAsync(Command(scenario), default);
            Assert.Equal(scenario.DriverId, created.DriverId);
            var line = Assert.Single(logger.Messages, message => message.StartsWith("Dispatch assignment result created", StringComparison.Ordinal));
            Assert.Contains("; documents waived True;", line, StringComparison.Ordinal);

            // ORD-002: the guards of the assigned order read the same driver with the same rules.
            var waivedOrders = OrderTransitionEligibilityOptions();
            waivedOrders.WaiveDocumentsForBusinessOwnDrivers = true;
            Assert.Equal(new AssignmentGuardSnapshot(true, true, true, true), await OrderGuardsAsync(scenario, waivedOrders));
            Assert.Equal(
                new AssignmentGuardSnapshot(true, false, true, true),
                await OrderGuardsAsync(scenario, OrderTransitionEligibilityOptions()));
            await SetOrganizationTypeAsync(scenario, DriverOrganizationTypes.Platform);
            Assert.Equal(new AssignmentGuardSnapshot(true, false, true, true), await OrderGuardsAsync(scenario, waivedOrders));
        }
        finally
        {
            await SetOrganizationTypeAsync(scenario, DriverOrganizationTypes.Business);
        }
    }

    [PostgreSqlContractFact]
    public async Task Document_waiver_never_reaches_an_external_driver_of_a_business_through_EXT001()
    {
        await using var scenario = await DispatchScenario.CreateAsync(fixture);
        var waived = WaivedEligibilityOptions();
        var actor = Assert.Single(await scenario.CreateExternalDriversAsync(1));
        var offer = await CreateExternalOfferService(fixture.AppDataSource, eligibility: waived).CreateAsync(
            new CreateExternalOfferCommand(
                scenario.DispatcherUserId,
                scenario.OrganizationId,
                $"ext-waiver-{Guid.NewGuid():N}",
                scenario.OrderId,
                5000,
                OccurredAt.AddMinutes(30),
                new ExternalOfferConstraints(["MOTORCYCLE"], [], false),
                false,
                "drv-doc-pilot-ext"),
            default);
        Assert.Equal(
            offer.Id,
            Assert.Single((await CreateExternalOfferService(fixture.AppDataSource, eligibility: waived)
                .ListEligibleAsync(actor, scenario.OrganizationId, null, default)).Items).Offer.Id);

        await scenario.ExecuteAdminAsync(
            "DELETE FROM drivers.driver_documents WHERE driver_id=@driver",
            P("driver", scenario.DriverId));

        // The external driver of the BUSINESS organization without documents is never eligible, waiver or not.
        Assert.Empty((await CreateExternalOfferService(fixture.AppDataSource, eligibility: waived)
            .ListEligibleAsync(actor, scenario.OrganizationId, null, default)).Items);
        var refused = await Assert.ThrowsAsync<ExternalOfferConflictException>(() =>
            CreateExternalOfferService(fixture.AppDataSource, eligibility: waived).AcceptAsync(
                new AcceptExternalOfferCommand(
                    actor,
                    scenario.OrganizationId,
                    $"ext-waiver-accept-{Guid.NewGuid():N}",
                    offer.Id,
                    "drv-doc-pilot-ext-accept"),
                default));
        Assert.Equal(ExternalOfferConflictCode.DriverIneligible, refused.Code);
        Assert.Equal(0L, await CountAssignmentsAsync(scenario.OrderId));

        await using var tenant = await TenantTransaction.BeginAsync(
            fixture.AppDataSource, "paqueteria_app", scenario.DispatcherUserId, [scenario.OrganizationId]);
        var candidate = Assert.Single(
            await new PostgreSqlDispatchDriverEligibilityReader().ReadExternalCandidatesAsync(
                tenant.Connection, tenant.Transaction, scenario.OrganizationId, scenario.CityId, null, 10, default),
            snapshot => snapshot.DriverId == scenario.DriverId);
        Assert.Equal(DriverOrganizationTypes.Business, candidate.OrganizationType);
        var result = DriverEligibilityPolicy.EvaluateExternal(
            new EvaluateExternalDriverEligibilityCommand(
                scenario.DispatcherUserId,
                scenario.OrganizationId,
                scenario.DriverId,
                scenario.CityId,
                null,
                new DriverCapacityRequirement(1, 500, 500, [new PackageSides(100, 80, 60)]),
                OccurredAt),
            candidate,
            waived.ToPolicy());
        Assert.False(result.DocumentsWaived);
        Assert.Equal(["REQUIRED_DOCUMENT_MISSING"], result.Rejections.Select(rejection => rejection.Code));
    }

    private static DispatchDriverEligibilityOptions WaivedEligibilityOptions()
    {
        var options = EligibilityOptions();
        options.WaiveDocumentsForBusinessOwnDrivers = true;
        return options;
    }

    private async Task<string[]> PickerReasonsAsync(DispatchScenario scenario, DispatchDriverEligibilityOptions eligibility)
    {
        var page = await CreateAssignableDriversQuery(eligibility).ListAsync(PickerQuery(scenario), default);
        return page.Items.Single(item => item.DriverId == scenario.DriverId).IneligibilityReasons.ToArray();
    }

    private async Task<DriverEligibilitySnapshot> ReadOwnSnapshotAsync(DispatchScenario scenario)
    {
        await using var tenant = await TenantTransaction.BeginAsync(
            fixture.AppDataSource, "paqueteria_app", scenario.DispatcherUserId, [scenario.OrganizationId]);
        var snapshot = await new PostgreSqlDispatchDriverEligibilityReader().ReadAsync(
            tenant.Connection,
            tenant.Transaction,
            new EvaluateOwnDriverEligibilityCommand(
                scenario.DispatcherUserId,
                scenario.OrganizationId,
                scenario.DriverId,
                scenario.CityId,
                null,
                new DriverCapacityRequirement(1, 500, 500, [new PackageSides(100, 80, 60)]),
                OccurredAt),
            default);
        return Assert.IsType<DriverEligibilitySnapshot>(snapshot);
    }

    private async Task<AssignmentGuardSnapshot> OrderGuardsAsync(
        DispatchScenario scenario,
        OrderTransitionDriverEligibilityOptions eligibility)
    {
        await using var tenant = await TenantTransaction.BeginAsync(
            fixture.AppDataSource, "paqueteria_app", scenario.DispatcherUserId, [scenario.OrganizationId]);
        var guards = await new PostgreSqlOrderAssignmentGuardReader(Options.Create(eligibility)).ReadAsync(
            tenant.Connection,
            tenant.Transaction,
            scenario.OrganizationId,
            scenario.OrderId,
            scenario.CityId,
            OccurredAt,
            default);
        await tenant.RollbackAsync();
        return guards;
    }

    private static Task SetOrganizationTypeAsync(DispatchScenario scenario, string organizationType) =>
        scenario.ExecuteAdminAsync(
            "UPDATE organizations.organizations SET organization_type=@type WHERE id=@org",
            P("type", organizationType),
            P("org", scenario.OrganizationId));

    /// <summary>Keeps the formatted messages of one logger, to read the DSP-002 result line.</summary>
    private sealed class CapturingLogger<T> : ILogger<T>
    {
        private readonly List<string> messages = [];

        public IReadOnlyList<string> Messages
        {
            get
            {
                lock (messages)
                {
                    return messages.ToArray();
                }
            }
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (messages)
            {
                messages.Add(formatter(state, exception));
            }
        }
    }
}
