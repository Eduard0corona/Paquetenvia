using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Custody.Application.ProofUploads;
using Custody.Infrastructure;
using Custody.Infrastructure.ProofStorage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Paqueteria.Infrastructure.Observability;

namespace Paqueteria.IntegrationTests.Custody;

/// <summary>
/// POD-001 on the S3-compatible provider (MinIO): AWSSDK.S3 4.x leaves <c>ListObjectsV2Response.S3Objects</c> null
/// when no key matches the prefix, so an empty <c>quarantine/</c> must list as no objects, and the Worker's validation
/// pass, which lists the quarantine on every cycle, must complete. Before the fix both threw a
/// <see cref="NullReferenceException"/>. Each test lists a bucket of its own, created empty: the collection's shared
/// bucket holds the quarantine objects the other tests leave.
/// </summary>
[Collection(SecureProofUploadCollection.Name)]
[Trait("Category", "SecureProofUpload")]
public sealed class MinioEmptyQuarantineTests(MinioProofStorageFixture fixture)
{
    [Fact]
    public async Task Listing_an_empty_quarantine_yields_no_objects()
    {
        var bucket = await CreateEmptyBucketAsync();
        using var storage = new S3CompatibleProofObjectStorage(Options.Create(new ProofStorageOptions
        {
            Provider = ProofStorageProvider.S3Compatible,
            ServiceUrl = fixture.Endpoint,
            PublicPresignUrl = fixture.Endpoint,
            Region = "us-east-1",
            Bucket = bucket,
            ForcePathStyle = true,
            MaximumBytes = 1024 * 1024,
            QuarantinePrefix = "quarantine/",
            FinalPrefix = "proofs/",
        }));

        var listed = new List<ProofObjectDescriptor>();
        await foreach (var descriptor in storage.ListQuarantineAsync(default))
        {
            listed.Add(descriptor);
        }

        Assert.Empty(listed);
    }

    [Fact]
    public async Task Validation_pass_over_an_empty_quarantine_completes()
    {
        var bucket = await CreateEmptyBucketAsync();
        await using var provider = BuildProvider(bucket);
        await using var scope = provider.CreateAsyncScope();

        // The pass lists the quarantine only when the storage and the scanner are on; otherwise it returns at once
        // and this test would prove nothing.
        Assert.IsType<S3CompatibleProofObjectStorage>(
            scope.ServiceProvider.GetRequiredService<IProofObjectStorage>());
        Assert.True(scope.ServiceProvider.GetRequiredService<IProofThreatScanner>().IsEnabled);

        await scope.ServiceProvider
            .GetRequiredService<IProofValidationProcessor>()
            .ProcessAvailableAsync(default);
    }

    private async Task<string> CreateEmptyBucketAsync()
    {
        var bucket = $"empty-quarantine-{Guid.NewGuid():N}";
        using var client = new AmazonS3Client(
            new BasicAWSCredentials(MinioProofStorageFixture.AccessKey, MinioProofStorageFixture.SecretKey),
            new AmazonS3Config
            {
                ServiceURL = fixture.Endpoint,
                ForcePathStyle = true,
                AuthenticationRegion = "us-east-1",
            });
        await client.PutBucketAsync(new PutBucketRequest { BucketName = bucket });
        return bucket;
    }

    /// <summary>
    /// The Custody composition of <see cref="SecureProofUploadPipelineTests"/> on <paramref name="bucket"/>, without a
    /// database: a pass over an empty quarantine claims no session.
    /// </summary>
    private ServiceProvider BuildProvider(string bucket)
    {
        var settings = new Dictionary<string, string?>
        {
            ["ProofStorage:Provider"] = "S3Compatible",
            ["ProofStorage:ThreatScanner"] = "Synthetic",
            ["ProofStorage:ServiceUrl"] = fixture.Endpoint,
            ["ProofStorage:PublicPresignUrl"] = fixture.Endpoint,
            ["ProofStorage:Region"] = "us-east-1",
            ["ProofStorage:Bucket"] = bucket,
            ["ProofStorage:ForcePathStyle"] = "true",
            ["ProofStorage:UploadUrlLifetimeMinutes"] = "15",
            ["ProofStorage:DownloadUrlLifetimeMinutes"] = "5",
            ["ProofStorage:SessionLifetimeMinutes"] = "30",
            ["ProofStorage:ProcessingIntervalSeconds"] = "1",
            ["ProofStorage:StaleValidationSeconds"] = "60",
            ["ProofStorage:MaximumConcurrency"] = "2",
            ["ProofStorage:MaximumBytes"] = "1048576",
            ["ProofStorage:MaximumTextBytes"] = "4096",
            ["ProofStorage:QuarantinePrefix"] = "quarantine/",
            ["ProofStorage:FinalPrefix"] = "proofs/",
        };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(settings)
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddTelemetryOrganizationPseudonym(configuration, new TestHostEnvironment());
        services.AddCustodyInfrastructure(configuration, new TestHostEnvironment());
        return services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
    }

    private sealed class TestHostEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = nameof(MinioEmptyQuarantineTests);
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } =
            new Microsoft.Extensions.FileProviders.NullFileProvider();
    }
}
