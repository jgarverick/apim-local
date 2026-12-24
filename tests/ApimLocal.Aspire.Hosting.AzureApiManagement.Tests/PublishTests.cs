using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Xunit;

namespace ApimLocal.AzureApiManagement.Tests;

/// <summary>Publishing must give exactly what Microsoft's integration gives without the bridge.</summary>
public sealed class PublishTests
{
    [Fact]
    public async Task Bridge_leaves_the_app_model_and_the_bicep_unchanged()
    {
        var configured = false;
        var with = await PublishedAsync(apim => apim.RunAsApimLocal(_ => configured = true));
        var without = await PublishedAsync(_ => { });

        Assert.False(configured);
        Assert.Equal(without.Resources, with.Resources);
        Assert.Equal(without.Bicep, with.Bicep);
        Assert.Contains("rate-limit", with.Bicep);
    }

    private static async Task<(string[] Resources, string Bicep)> PublishedAsync(Action<IResourceBuilder<global::Aspire.Hosting.Azure.AzureApiManagementResource>> bridge)
    {
        var output = Directory.CreateTempSubdirectory("apim-local-publish").FullName;
        try
        {
            var builder = DistributedApplication.CreateBuilder(["--operation", "publish", "--step", "publish-manifest", "--output-path", output]);
            builder.AddAzureContainerAppEnvironment("env");
            var catalog = builder.AddContainer("catalog", "nginx").WithHttpEndpoint(targetPort: 80).WithExternalHttpEndpoints();
            var apim = builder.AddAzureApiManagement("apim", new() { PublisherEmail = "a@example.com", PublisherName = "Contoso" });
            bridge(apim);
            apim.AddApi("catalog-api", catalog, "catalog").WithInboundPolicy("<rate-limit calls=\"5\" renewal-period=\"60\" />");
            using var app = builder.Build();
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            limit.CancelAfter(TimeSpan.FromMinutes(2));
            await app.RunAsync(limit.Token);
            Assert.False(limit.IsCancellationRequested, "Publishing took longer than two minutes.");
            return (builder.Resources.Select(r => $"{r.GetType().Name} {r.Name}").ToArray(), File.ReadAllText(Path.Combine(output, "apim.module.bicep")));
        }
        finally { Directory.Delete(output, recursive: true); }
    }
}
