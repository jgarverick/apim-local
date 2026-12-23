using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApimLocalBridge;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Azure;
using Azure.Provisioning.ApiManagement;
using Xunit;

namespace ApimLocal.AzureApiManagement.Tests;

/// <summary>The artifacts and settings the bridge makes from a model, checked without starting anything.</summary>
public sealed class ArtifactTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("apim-local-bridge").FullName;
    private readonly IDistributedApplicationBuilder _builder = DistributedApplication.CreateBuilder(Array.Empty<string>());
    private readonly IResourceBuilder<AzureApiManagementResource> _apim;
    private readonly IResourceBuilder<ContainerResource> _catalog;

    public ArtifactTests()
    {
        _apim = _builder.AddAzureApiManagement("apim", new() { PublisherEmail = "a@example.com", PublisherName = "Contoso" });
        _catalog = _builder.AddContainer("catalog", "nginx").WithHttpEndpoint(targetPort: 80, name: "http").WithExternalHttpEndpoints();
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private GeneratedArtifacts Write() => new ArtifactWriter(ModelReader.Read(_apim, _builder.Resources)).Write(_root);
    private string Read(string path) => File.ReadAllText(Path.Combine(_root, path));
    private JsonElement Properties(string path) => JsonDocument.Parse(Read(path)).RootElement.GetProperty("properties");

    [Fact]
    public void Api_with_a_compute_backend_gets_its_information_operations_policy_and_local_url()
    {
        var api = _apim.AddApi("catalog-api", _catalog, "catalog", displayName: "Catalog", subscriptionRequired: false)
            .WithInboundPolicy("<rate-limit calls=\"5\" renewal-period=\"60\" />");
        api.AddOperation("list", "GET", "/items").WithInboundPolicy("<set-variable name=\"a\" value=\"1\" />");

        var artifacts = Write();

        var information = Properties("apis/catalog-api/apiInformation.json");
        Assert.Equal("catalog", information.GetProperty("path").GetString());
        Assert.False(information.GetProperty("subscriptionRequired").GetBoolean());
        Assert.Contains("operationId: \"list\"", Read("apis/catalog-api/specification.yaml"));
        Assert.Contains("rate-limit", Read("apis/catalog-api/policy.xml"));
        Assert.Contains("set-variable", Read("apis/catalog-api/operations/list/policy.xml"));

        var backend = Assert.Single(artifacts.Backends);
        Assert.Contains($"backend-id=\"{backend.Name}\"", Read("apis/catalog-api/policy.xml"));
        Assert.True(File.Exists(Path.Combine(_root, "backends", backend.Name, "backendInformation.json")));
        var url = Assert.IsType<ReferenceExpression>(backend.Url);
        Assert.Equal("{catalog.bindings.http.url}", url.ValueExpression);
        Assert.Empty(artifacts.Warnings);
    }

    [Fact]
    public void Reading_the_model_leaves_the_app_model_as_it_was()
    {
        _apim.AddApi("catalog-api", _catalog, "catalog");
        var before = _catalog.Resource.Annotations.ToList();
        Write();
        Assert.Equal(before, _catalog.Resource.Annotations);
    }

    [Fact]
    public void Prefers_the_http_endpoint_over_https()
    {
        var secure = _builder.AddContainer("secure", "nginx").WithHttpsEndpoint(targetPort: 443, name: "https").WithHttpEndpoint(targetPort: 80, name: "http").WithExternalHttpEndpoints();
        _apim.AddApi("secure-api", secure, "secure");
        Assert.Equal("{secure.bindings.http.url}", Assert.IsType<ReferenceExpression>(Assert.Single(Write().Backends).Url).ValueExpression);
    }

    [Fact]
    public void Fragments_products_and_subscriptions_are_written()
    {
        var fragment = _apim.AddPolicyFragment("headers", "<set-header name=\"x\" exists-action=\"override\"><value>1</value></set-header>");
        var api = _apim.AddApi("catalog-api", _catalog, "catalog").WithInboundPolicyFragment(fragment);
        _apim.WithInboundPolicy("<set-variable name=\"global\" value=\"1\" />");
        _apim.AddProduct("starter", "Starter").WithApi(api).AddSubscription("client", "Client");

        var artifacts = Write();

        Assert.Contains("<set-header", Read("policy fragments/headers/policy.xml"));
        Assert.Contains("fragment-id=\"headers\"", Read("apis/catalog-api/policy.xml"));
        Assert.Contains("global", Read("policy.xml"));
        Assert.Equal("Starter", Properties("products/starter/productInformation.json").GetProperty("displayName").GetString());
        Assert.True(File.Exists(Path.Combine(_root, "products", "starter", "apis", "catalog-api", "productApiInformation.json")));
        Assert.Equal("/products/starter", Properties("subscriptions/client/subscriptionInformation.json").GetProperty("scope").GetString());
        Assert.Equal(["client"], artifacts.Subscriptions);
    }

    [Fact]
    public void Secrets_stay_out_of_the_files()
    {
        var secret = _builder.AddParameter("upstream", "top-secret", secret: true);
        _apim.AddNamedValue("region", "westus3");
        _apim.AddSecretNamedValue("upstream-key", secret, displayName: "UpstreamKey");
        _apim.AddKeyVaultNamedValue("vaulted", _builder.AddAzureKeyVault("vault").GetSecret("shared"));

        var artifacts = Write();

        Assert.Equal("westus3", Properties("named values/region/namedValueInformation.json").GetProperty("value").GetString());
        Assert.Equal("UpstreamKey", Properties("named values/upstream-key/namedValueInformation.json").GetProperty("displayName").GetString());
        Assert.Same(secret.Resource, Assert.Single(artifacts.NamedValues).Value);
        Assert.Equal(["vaulted"], artifacts.KeyVaultNamedValues);
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("top-secret", File.ReadAllText(file));
    }

    [Fact]
    public void Imported_document_keeps_its_operations_and_gains_the_declared_ones()
    {
        var document = Path.Combine(_root, "..", $"{Guid.NewGuid():N}.json");
        File.WriteAllText(document, """{"openapi":"3.0.1","info":{"title":"t","version":"1"},"paths":{"/items":{"get":{"operationId":"imported","responses":{"200":{"description":"OK"}}}}}}""");
        try
        {
            _apim.AddApi("plain-api", _catalog, "plain").WithOpenApiDocument(document);
            _apim.AddApi("extra-api", _catalog, "extra").WithOpenApiDocument(document).AddOperation("declared", "POST", "/items");
            Write();
        }
        finally { File.Delete(document); }

        Assert.StartsWith("{\"openapi\"", Read("apis/plain-api/specification.json"));
        var merged = Read("apis/extra-api/specification.json");
        Assert.Contains("imported", merged);
        Assert.Contains("declared", merged);
        Assert.DoesNotContain("{*path}", merged);
    }

    [Fact]
    public void OpenApi_endpoint_is_downloaded_from_the_service_that_owns_it()
    {
        _apim.AddApi("catalog-api", _catalog, "catalog").WithOpenApiEndpoint("/openapi/v1.json");
        var artifacts = Write();
        var link = Assert.Single(artifacts.OpenApiLinks);
        Assert.Same(_catalog.Resource, link.Service);
        Assert.Equal("{catalog.bindings.http.url}/openapi/v1.json", link.Url.ValueExpression);
        Assert.Equal("apis/catalog-api/specification.json", link.Path);
        Assert.Single(artifacts.Backends);
        Assert.Empty(artifacts.Warnings);
    }

    [Fact]
    public void Pool_uses_its_preferred_member_and_says_so()
    {
        var second = _apim.AddBackend("second", ReferenceExpression.Create($"https://second.example.com"), new AzureApiManagementBackendOptions { ManagedIdentityResource = "api://shared" });
        var first = _apim.AddBackend("first", ReferenceExpression.Create($"https://first.example.com"), new AzureApiManagementBackendOptions { ManagedIdentityResource = "api://shared" });
        var pool = _apim.AddBackendPool("pool").WithBackend(first, priority: 1).WithBackend(second, priority: 2);
        _apim.AddApi("pooled-api", "pooled").WithBackend(pool);

        var artifacts = Write();

        var url = Assert.Single(artifacts.Backends, b => b.Name == "pool").Url;
        Assert.Equal("https://first.example.com", Assert.IsType<ReferenceExpression>(url).ValueExpression);
        Assert.Contains(artifacts.Warnings, w => w.Contains("'pool' goes to 'first'"));
        // The managed identity's client ID exists only in Azure.
        Assert.Contains("client-id=\"azure-only\"", Read("apis/pooled-api/policy.xml"));
    }

    [Fact]
    public void The_AppHosts_own_infrastructure_changes_are_included()
    {
        _apim.AddApi("catalog-api", _catalog, "catalog");
        _apim.ConfigureInfrastructure(i => i.GetProvisionableResources().OfType<ApiManagementApi>().Single().DisplayName = "Renamed");
        Write();
        Assert.Equal("Renamed", Properties("apis/catalog-api/apiInformation.json").GetProperty("displayName").GetString());
    }

    [Fact]
    public void Files_from_an_earlier_model_are_deleted()
    {
        Directory.CreateDirectory(Path.Combine(_root, "apis", "old"));
        File.WriteAllText(Path.Combine(_root, "apis", "old", "policy.xml"), "<policies />");
        _apim.AddApi("catalog-api", _catalog, "catalog");
        Write();
        Assert.False(Directory.Exists(Path.Combine(_root, "apis", "old")));
        Assert.True(File.Exists(Path.Combine(_root, "apis", "catalog-api", "policy.xml")));
    }

    [Fact]
    public void Model_that_cannot_deploy_fails_with_the_services_name()
    {
        _apim.AddApi("no-backend", "path");
        var error = Assert.Throws<InvalidOperationException>(Write);
        Assert.Contains("'apim'", error.Message);
        Assert.Contains("no-backend", error.Message);
    }

    [Fact]
    public void Gateway_settings_from_the_AppHost_win_and_the_rest_come_from_parameters()
    {
        var mine = _builder.AddParameter("mine", "k", secret: true);
        var gateway = _builder.AddApimLocalTool("apim").WithSubscription("client", mine).WithBackend("b", _catalog);
        var artifacts = new GeneratedArtifacts();
        artifacts.Subscriptions.AddRange(["client", "other"]);
        artifacts.Backends.Add(new ApimLocalBackend("b", "http://model"));
        artifacts.KeyVaultNamedValues.Add("shared_secret");

        GatewaySettings.Apply(gateway, artifacts);

        var settings = gateway.Resource.Settings;
        Assert.Same(mine.Resource, settings.FindSubscription("client")!.Key);
        Assert.Equal("apim-other-key", Assert.IsType<ParameterResource>(settings.FindSubscription("other")!.Key).Name);
        Assert.IsNotType<string>(Assert.Single(settings.Backends).Url);
        var vaulted = Assert.IsType<ParameterResource>(Assert.Single(settings.NamedValues).Value);
        Assert.Equal("apim-shared-secret", vaulted.Name);
        Assert.Contains(vaulted, _builder.Resources);
    }
}
