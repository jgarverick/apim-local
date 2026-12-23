using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting.ApimLocalBridge;

/// <summary>An API whose operations come from its service's OpenAPI endpoint, which answers only once the service runs.</summary>
internal sealed record OpenApiLink(string Api, ReferenceExpression Url, IResource? Service, string Path, IReadOnlyList<DeclaredOperation> Operations)
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(10) };

    /// <summary>How long the gateway waits for the document before it starts without it.</summary>
    private static readonly TimeSpan DefaultWait = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Downloads the document into the artifacts folder. When that fails, the API keeps the operations the
    /// AppHost declares, and the gateway still starts.
    /// </summary>
    public async Task DownloadAsync(string root, ResourceNotificationService notifications, ILogger logger, CancellationToken cancellationToken, TimeSpan? wait = null)
    {
        var file = System.IO.Path.Combine([root, .. Path.Split('/')]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(wait ?? DefaultWait);
        Exception? last = null;
        try
        {
            if (Service is not null) await notifications.WaitForResourceHealthyAsync(Service.Name, timeout.Token);
            var url = await Url.GetValueAsync(timeout.Token);
            while (true)
            {
                try
                {
                    var document = await Client.GetStringAsync(url, timeout.Token);
                    await File.WriteAllTextAsync(file, Specification.Merge(document, Operations), timeout.Token);
                    return;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !timeout.IsCancellationRequested)
                {
                    // A running service can take a moment to listen.
                    last = ex;
                    await Task.Delay(TimeSpan.FromMilliseconds(500), timeout.Token);
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Couldn't download the OpenAPI document of the API '{Api}', so only its policies and declared operations run: {Reason} Restart the gateway to try again.",
                Api, (last ?? ex).Message);
            if (!File.Exists(file) && Operations.Count > 0)
                await File.WriteAllTextAsync(file, Specification.Create(Api, Operations), cancellationToken);
        }
    }
}
