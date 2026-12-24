using Drivers.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Paqueteria.UnitTests.Security;

namespace Paqueteria.UnitTests.Drivers;

/// <summary>
/// DRV-DOC-PILOT-OWN-DRIVERS-2026-12-24 (U1 "Sin documentos en piloto"): <c>Drivers:Eligibility:WaiveDocumentsForBusinessOwnDrivers</c>
/// is off by default; on, it is refused with <c>Drivers:Documents:Enabled</c> and on any host that is neither the pilot
/// (<c>PAQUETERIA_DEPLOYMENT_CLASS=PILOT_REAL_PEOPLE</c>) nor synthetic. The H3 lists stay required with it. The
/// process variable is cleared so only the host configuration speaks (the real hosts read the process environment
/// into it).
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class DriverDocumentWaiverOptionsTests
{
    private const string Waiver = "Drivers:Eligibility:WaiveDocumentsForBusinessOwnDrivers";

    [Fact]
    public void The_waiver_is_off_by_default_and_reaches_every_module_policy()
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", null);
        using (var provider = Build("Production", Settings(waiver: null)))
        {
            var options = provider.GetRequiredService<IOptions<DriversOptions>>().Value;
            Assert.False(options.Eligibility.WaiveDocumentsForBusinessOwnDrivers);
        }

        Assert.False(new DriverEligibilityOptions().WaiveDocumentsForBusinessOwnDrivers);
        Assert.False(new global::Dispatch.Infrastructure.DispatchDriverEligibilityOptions().ToPolicy().WaiveDocumentsForBusinessOwnDrivers);
        Assert.False(new global::Routing.Infrastructure.RoutingDriverEligibilityOptions().ToPolicy().WaiveDocumentsForBusinessOwnDrivers);
        Assert.False(new global::Orders.Infrastructure.Orders.OrderTransitionDriverEligibilityOptions().ToPolicy().WaiveDocumentsForBusinessOwnDrivers);
        Assert.True(new global::Dispatch.Infrastructure.DispatchDriverEligibilityOptions { WaiveDocumentsForBusinessOwnDrivers = true }.ToPolicy().WaiveDocumentsForBusinessOwnDrivers);
        Assert.True(new global::Routing.Infrastructure.RoutingDriverEligibilityOptions { WaiveDocumentsForBusinessOwnDrivers = true }.ToPolicy().WaiveDocumentsForBusinessOwnDrivers);
        Assert.True(new global::Orders.Infrastructure.Orders.OrderTransitionDriverEligibilityOptions { WaiveDocumentsForBusinessOwnDrivers = true }.ToPolicy().WaiveDocumentsForBusinessOwnDrivers);
    }

    [Theory]
    [InlineData("Production", "PILOT_REAL_PEOPLE")]
    [InlineData("Staging", "PILOT_REAL_PEOPLE")]
    [InlineData("Development", "PILOT_REAL_PEOPLE")]
    [InlineData("Production", "DEV_SYNTHETIC")]
    [InlineData("Development", null)]
    [InlineData("Testing", null)]
    [InlineData("DevSynthetic", null)]
    public void The_pilot_and_synthetic_hosts_accept_the_waiver(string environment, string? deployment)
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", null);
        using var provider = Build(environment, Settings(waiver: "true", deployment: deployment));
        Assert.True(provider.GetRequiredService<IOptions<DriversOptions>>().Value.Eligibility.WaiveDocumentsForBusinessOwnDrivers);
    }

    [Theory]
    [InlineData("Production", null)]
    [InlineData("Staging", null)]
    [InlineData("Production", "PRODUCTION")]
    [InlineData("Development", "PRODUCTION")]
    [InlineData("Testing", "pilot_real_people")]
    [InlineData(null, null)]
    public void A_host_outside_the_pilot_refuses_the_waiver(string? environment, string? deployment)
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", null);
        var message = Fails(environment, Settings(waiver: "true", deployment: deployment));
        Assert.Contains(Waiver + " is accepted only under PAQUETERIA_DEPLOYMENT_CLASS=PILOT_REAL_PEOPLE", message, StringComparison.Ordinal);
        if (deployment is not null)
        {
            Assert.DoesNotContain(deployment, message.Replace("PILOT_REAL_PEOPLE", string.Empty, StringComparison.Ordinal), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("Production", "PILOT_REAL_PEOPLE")]
    [InlineData("Testing", null)]
    public void Recording_documents_refuses_the_waiver(string environment, string? deployment)
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", deployment);
        var settings = Settings(waiver: "true", deployment: deployment);
        settings["Drivers:Documents:Enabled"] = "true";
        settings["Drivers:Documents:Gate007DecisionId"] = "GATE-007-DRIVER-DOCUMENTS-RESOLVED";

        var message = Fails(environment, settings);

        Assert.Contains(Waiver + " requires Drivers:Documents:Enabled=false", message, StringComparison.Ordinal);

        // Turning the waiver off keeps the same documents host valid: the refusal is the waiver's own.
        settings[Waiver] = "false";
        using var provider = Build(environment, settings);
        Assert.True(provider.GetRequiredService<IOptions<DriversOptions>>().Value.Documents.Enabled);
    }

    [Fact]
    public void The_waiver_keeps_the_H3_lists_required()
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", null);
        var settings = Settings(waiver: "true", deployment: "PILOT_REAL_PEOPLE");
        settings.Remove("Drivers:Eligibility:RequiredDocumentTypesByVehicleType:WALKER:0");

        var message = Fails("Production", settings);

        Assert.Contains(
            "Drivers:Eligibility must define a valid document and capacity policy for every vehicle type.",
            message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void A_waiver_value_that_is_not_a_boolean_does_not_start()
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", null);
        using var provider = Build("Production", Settings(waiver: "yes", deployment: "PILOT_REAL_PEOPLE"));
        Assert.ThrowsAny<InvalidOperationException>(() => provider.GetRequiredService<IOptions<DriversOptions>>().Value);
    }

    /// <summary>The pilot's H3 lists and capacities, so the only variable under test is the waiver.</summary>
    private static Dictionary<string, string?> Settings(string? waiver, string? deployment = null)
    {
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Drivers:Provider"] = "PostgreSql",
            ["ConnectionStrings:Paqueteria"] = "Host=localhost;Database=unit;Username=unit;Password=unit",
        };
        foreach (var vehicle in new[] { "MOTORCYCLE", "CAR", "VAN" })
        {
            var types = new[] { "IDENTITY", "DRIVER_LICENSE", "VEHICLE_CARD", "INSURANCE" };
            for (var index = 0; index < types.Length; index++)
            {
                settings[$"Drivers:Eligibility:RequiredDocumentTypesByVehicleType:{vehicle}:{index}"] = types[index];
            }
        }

        settings["Drivers:Eligibility:RequiredDocumentTypesByVehicleType:BICYCLE:0"] = "IDENTITY";
        settings["Drivers:Eligibility:RequiredDocumentTypesByVehicleType:WALKER:0"] = "IDENTITY";
        foreach (var vehicle in new[] { "MOTORCYCLE", "CAR", "VAN", "BICYCLE", "WALKER" })
        {
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumPackageCount"] = "5";
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumTotalWeightGrams"] = "20000";
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumSinglePackageWeightGrams"] = "10000";
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumLengthMillimeters"] = "400";
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumWidthMillimeters"] = "400";
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumHeightMillimeters"] = "350";
        }

        if (waiver is not null)
        {
            settings[Waiver] = waiver;
        }

        if (deployment is not null)
        {
            settings["PAQUETERIA_DEPLOYMENT_CLASS"] = deployment;
        }

        return settings;
    }

    private static string Fails(string? environment, Dictionary<string, string?> settings)
    {
        using var provider = Build(environment, settings);
        var failure = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<DriversOptions>>().Value);
        return failure.Message + " " + string.Join(' ', failure.Failures);
    }

    private static ServiceProvider Build(string? environment, Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        if (environment is not null)
        {
            services.AddSingleton<IHostEnvironment>(new UnitHostEnvironment(environment));
        }

        services.AddDriversInfrastructure(configuration);
        return services.BuildServiceProvider();
    }

    private sealed class UnitHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = nameof(DriverDocumentWaiverOptionsTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
