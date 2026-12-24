using System.Net;
using System.Net.Sockets;
using System.Text;
using Aspire.Hosting.ApimLocalBridge;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace ApimLocal.AzureApiManagement.Tests;

/// <summary>Downloading the OpenAPI document of a running service.</summary>
public sealed class OpenApiLinkTests : IDisposable
{
    private static readonly DeclaredOperation Declared = new("POST", "/extra", "declared", null);
    private readonly string _root = Directory.CreateTempSubdirectory("apim-local-openapi").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public async Task Waits_for_the_document_and_adds_the_declared_operations()
    {
        var port = FreePort();
        using var listener = new HttpListener { Prefixes = { $"http://127.0.0.1:{port}/" } };
        listener.Start();
        var served = Task.Run(async () =>
        {
            // Not ready the first time, as a service that's still starting.
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var context = await listener.GetContextAsync();
                context.Response.StatusCode = attempt == 0 ? 503 : 200;
                if (attempt == 1) await context.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes("""{"openapi":"3.0.1","info":{"title":"t","version":"1"},"paths":{"/items":{"get":{"operationId":"imported","responses":{}}}}}"""));
                context.Response.Close();
            }
        }, TestContext.Current.CancellationToken);

        await DownloadAsync(port, TimeSpan.FromSeconds(20));
        // Bounded: if the download gave up first, the listener would wait for a second request forever.
        await served.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        var document = File.ReadAllText(Path.Combine(_root, "specification.json"));
        Assert.Contains("imported", document);
        Assert.Contains("declared", document);
    }

    [Fact]
    public async Task Starts_with_the_declared_operations_when_the_service_does_not_answer()
    {
        await DownloadAsync(FreePort(), TimeSpan.FromSeconds(1));
        Assert.Contains("declared", File.ReadAllText(Path.Combine(_root, "specification.json")));
    }

    private Task DownloadAsync(int port, TimeSpan timeout)
        => new OpenApiLink("api", ReferenceExpression.Create($"http://127.0.0.1:{port.ToString()}/openapi.json"), Service: null, "specification.json", [Declared])
            .DownloadAsync(_root, notifications: null!, NullLogger.Instance, TestContext.Current.CancellationToken, timeout);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}
