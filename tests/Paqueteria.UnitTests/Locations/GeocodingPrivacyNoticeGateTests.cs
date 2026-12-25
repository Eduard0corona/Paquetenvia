using Locations.Application.Geocoding;
using Locations.Infrastructure;
using Locations.Infrastructure.Geocoding;
using Locations.Infrastructure.Geocoding.GoogleMaps;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Paqueteria.Infrastructure.Security;
using Paqueteria.UnitTests.Security;

namespace Paqueteria.UnitTests.Locations;

/// <summary>
/// PRIVACY-NOTICE-VERSION-GUARD-2026-12-25: the privacy notice of 2026-12-11 keeps provider geocoding off. Where people
/// are real, Locations:GeocodingProvider=GoogleMaps needs Locations:GoogleMaps:Gate007DecisionId naming the GATE-007 row
/// of a privacy-notice version that covers it; Development, Testing and DEV_SYNTHETIC need none, and a row that leaves
/// provider geocoding out is refused on every host.
/// </summary>
[Collection(ProcessEnvironmentCollection.Name)]
public sealed class GeocodingPrivacyNoticeGateTests
{
    private const string ApiKey = "AIzaSyTEST-not-a-real-key-000000000000";
    private const string CoveringRow = "GATE-007-PRIVACY-NOTICE-2027-01-15";
    private const string Setting = "Locations:GoogleMaps:Gate007DecisionId";

    [Theory]
    [InlineData("Production", null)]
    [InlineData("Staging", null)]
    [InlineData("Production", "PILOT_REAL_PEOPLE")]
    [InlineData("Development", "PILOT_REAL_PEOPLE")]
    public void Google_geocoding_where_people_are_real_requires_a_covering_row(string environment, string? deployment)
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", deployment);
        var missing = Fails(environment, Google());
        Assert.Contains("Locations:GeocodingProvider=GoogleMaps outside Development, Testing and DEV_SYNTHETIC", missing,
            StringComparison.Ordinal);
        Assert.Contains("PILOT_REAL_PEOPLE", missing, StringComparison.Ordinal);

        foreach (var row in PrivacyNoticeCoverage.RowsThatLeaveTheFeaturesOut)
        {
            var message = Fails(environment, Google(row));
            Assert.Contains(Setting + " names a GATE-007 row that leaves provider geocoding out", message, StringComparison.Ordinal);
            Assert.DoesNotContain(row, message, StringComparison.Ordinal);
            Assert.DoesNotContain(ApiKey, message, StringComparison.Ordinal);
        }

        using var provider = Build(environment, Google(CoveringRow));
        Assert.IsType<GoogleMapsGeocodingProvider>(provider.GetRequiredService<IGeocodingProvider>());
    }

    [Theory]
    [InlineData("Development", null)]
    [InlineData("Testing", null)]
    [InlineData("Production", "DEV_SYNTHETIC")]
    public void Synthetic_hosts_select_Google_without_an_id_as_before(string environment, string? deployment)
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", deployment);
        using var provider = Build(environment, Google());
        Assert.IsType<GoogleMapsGeocodingProvider>(provider.GetRequiredService<IGeocodingProvider>());
    }

    [Theory]
    [InlineData("Testing", null)]
    [InlineData("Production", "PILOT_REAL_PEOPLE")]
    public void A_left_out_or_malformed_id_is_refused_even_with_the_manual_pin(string environment, string? deployment)
    {
        using var deploymentClass = new ProcessEnvironmentVariable("PAQUETERIA_DEPLOYMENT_CLASS", deployment);
        foreach (var row in PrivacyNoticeCoverage.RowsThatLeaveTheFeaturesOut)
        {
            var message = Fails(environment, Manual(row));
            Assert.Contains(Setting + " names a GATE-007 row that leaves provider geocoding out", message, StringComparison.Ordinal);
        }

        foreach (var malformed in new[] { "PENDING", "GATE-007-x", "gate-007-new-notice", "GATE-003-GOOGLE-PILOT-2026-12-11" })
        {
            var message = Fails(environment, Manual(malformed));
            Assert.Contains(Setting + " must name", message, StringComparison.Ordinal);
            Assert.DoesNotContain(malformed, message, StringComparison.Ordinal);
        }

        using var provider = Build(environment, Manual());
        Assert.IsType<ManualGeocodingProvider>(provider.GetRequiredService<IGeocodingProvider>());
    }

    private static Dictionary<string, string?> Google(string? gate = null)
    {
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Locations:GeocodingProvider"] = "GoogleMaps",
            ["Locations:GoogleMaps:ApiKey"] = ApiKey,
        };
        if (gate is not null)
        {
            settings[Setting] = gate;
        }

        return settings;
    }

    private static Dictionary<string, string?> Manual(string? gate = null)
    {
        var settings = new Dictionary<string, string?>(StringComparer.Ordinal) { ["Locations:GeocodingProvider"] = "Manual" };
        if (gate is not null)
        {
            settings[Setting] = gate;
        }

        return settings;
    }

    private static string Fails(string environment, Dictionary<string, string?> settings)
    {
        using var provider = Build(environment, settings);
        var failure = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<LocationsOptions>>().Value);
        return failure.Message + " " + string.Join(' ', failure.Failures);
    }

    private static ServiceProvider Build(string environment, Dictionary<string, string?> settings)
    {
        settings["ConnectionStrings:Paqueteria"] = "Host=localhost;Database=not-used;Username=not-used;Password=not-used";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLocationsInfrastructure(configuration, new Host(environment));
        return services.BuildServiceProvider();
    }

    private sealed class Host(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = nameof(GeocodingPrivacyNoticeGateTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
