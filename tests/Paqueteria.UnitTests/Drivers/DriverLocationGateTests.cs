using Drivers.Application.Locations;
using Drivers.Infrastructure;
using Drivers.Infrastructure.Locations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Paqueteria.Infrastructure.Security;
using Paqueteria.UnitTests.Security;

namespace Paqueteria.UnitTests.Drivers;

/// <summary>
/// PRIVACY-NOTICE-VERSION-GUARD-2026-12-25: the privacy notice of 2026-12-11 keeps driver location (DRV-003) off. Where
/// people are real the location lane takes its Disabled path (503) until Drivers:LocationTelemetry:Gate007DecisionId names
/// the GATE-007 row of a privacy-notice version that covers driver location; Development, Testing and DEV_SYNTHETIC keep
/// the lane as before. A row that leaves driver location out is refused at start on every host.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class DriverLocationGateTests
{
    private const string CoveringRow = "GATE-007-PRIVACY-NOTICE-2027-01-15";

    [Theory]
    [InlineData("Production", null)]
    [InlineData("Staging", null)]
    [InlineData("Production", "PILOT_REAL_PEOPLE")]
    [InlineData("Testing", "PILOT_REAL_PEOPLE")]
    public void Where_people_are_real_the_lane_is_closed_without_a_covering_row(string environment, string? deployment)
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", deployment);
        Assert.False(DriverLocationGate.IsOpen(Options(), new Host(environment)));
        foreach (var row in PrivacyNoticeCoverage.RowsThatLeaveTheFeaturesOut)
        {
            Assert.False(DriverLocationGate.IsOpen(Options(row), new Host(environment)));
        }

        Assert.True(DriverLocationGate.IsOpen(Options(CoveringRow), new Host(environment)));
        Assert.False(DriverLocationGate.IsOpen(Options(CoveringRow, DriversProviderKind.Disabled), new Host(environment)));
        Assert.False(DriverLocationGate.IsOpen(Options(), null));
    }

    [Theory]
    [InlineData("Development", null)]
    [InlineData("Testing", null)]
    [InlineData("DevSynthetic", null)]
    [InlineData("Production", "DEV_SYNTHETIC")]
    public void Synthetic_hosts_keep_the_lane_as_before(string environment, string? deployment)
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", deployment);
        Assert.True(DriverLocationGate.IsOpen(Options(), new Host(environment)));
        Assert.False(DriverLocationGate.IsOpen(Options(provider: DriversProviderKind.Disabled), new Host(environment)));
    }

    [Theory]
    [InlineData("Production", "PILOT_REAL_PEOPLE")]
    [InlineData("Testing", null)]
    public void A_left_out_row_is_refused_at_start_on_every_host(string environment, string? deployment)
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", deployment);
        foreach (var row in PrivacyNoticeCoverage.RowsThatLeaveTheFeaturesOut)
        {
            var message = Fails(environment, Settings(row));
            Assert.Contains(
                "Drivers:LocationTelemetry:Gate007DecisionId names a GATE-007 row that leaves driver location out",
                message,
                StringComparison.Ordinal);
            Assert.DoesNotContain(row, message, StringComparison.Ordinal);
        }

        foreach (var malformed in new[] { "PENDING", "GATE-007-x", "gate-007-new-notice", "GATE-004-RESOLVED" })
        {
            var message = Fails(environment, Settings(malformed));
            Assert.Contains("Drivers:LocationTelemetry:Gate007DecisionId must name", message, StringComparison.Ordinal);
            Assert.DoesNotContain(malformed, message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_pilot_host_serves_the_Disabled_path_until_a_covering_row_is_named()
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", "PILOT_REAL_PEOPLE");
        using (var provider = Build("Production", Settings()))
        using (var scope = provider.CreateScope())
        {
            Assert.Equal(string.Empty, provider.GetRequiredService<IOptions<DriversOptions>>().Value.LocationTelemetry.Gate007DecisionId);
            Assert.IsType<DisabledDriverLocationIngestionService>(
                scope.ServiceProvider.GetRequiredService<IDriverLocationIngestionService>());
        }

        using (var provider = Build("Production", Settings(CoveringRow)))
        using (var scope = provider.CreateScope())
        {
            Assert.IsType<PostgreSqlDriverLocationIngestionService>(
                scope.ServiceProvider.GetRequiredService<IDriverLocationIngestionService>());
        }
    }

    [Fact]
    public void A_testing_host_keeps_the_PostgreSql_lane_without_an_id()
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", null);
        using var provider = Build("Testing", Settings());
        using var scope = provider.CreateScope();
        Assert.IsType<PostgreSqlDriverLocationIngestionService>(
            scope.ServiceProvider.GetRequiredService<IDriverLocationIngestionService>());
    }

    private static DriversOptions Options(string? gate = null, DriversProviderKind provider = DriversProviderKind.PostgreSql) =>
        new()
        {
            Provider = provider,
            LocationTelemetry = new DriverLocationTelemetryOptions { Gate007DecisionId = gate ?? string.Empty },
        };

    private static Dictionary<string, string?> Settings(string? gate = null)
    {
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Drivers:Provider"] = "PostgreSql",
            ["ConnectionStrings:Paqueteria"] = "Host=localhost;Database=unit;Username=unit;Password=unit",
        };
        foreach (var vehicle in new[] { "MOTORCYCLE", "CAR", "VAN", "BICYCLE", "WALKER" })
        {
            settings[$"Drivers:Eligibility:RequiredDocumentTypesByVehicleType:{vehicle}:0"] = "IDENTITY";
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumPackageCount"] = "5";
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumTotalWeightGrams"] = "20000";
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumSinglePackageWeightGrams"] = "10000";
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumLengthMillimeters"] = "400";
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumWidthMillimeters"] = "400";
            settings[$"Drivers:Eligibility:VehicleCapacity:{vehicle}:MaximumHeightMillimeters"] = "350";
        }

        if (gate is not null)
        {
            settings[DriverLocationGate.SettingName] = gate;
        }

        return settings;
    }

    private static string Fails(string environment, Dictionary<string, string?> settings)
    {
        using var provider = Build(environment, settings);
        var failure = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<DriversOptions>>().Value);
        return failure.Message + " " + string.Join(' ', failure.Failures);
    }

    private static ServiceProvider Build(string environment, Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddSingleton<IHostEnvironment>(new Host(environment));
        services.AddDriversInfrastructure(configuration);
        return services.BuildServiceProvider();
    }

    private sealed class Host(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = nameof(DriverLocationGateTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
