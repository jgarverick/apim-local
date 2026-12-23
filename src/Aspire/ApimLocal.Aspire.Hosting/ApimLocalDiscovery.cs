using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ApimLocal.Contract;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Lets editors find the gateway Aspire started. While the gateway runs, <c>.apim-local/aspire.json</c> next to
/// the artifacts folder holds its URL, its management key, and its process or container.
/// </summary>
internal static class ApimLocalDiscovery
{
    private const string ContainerIdProperty = "container.id";
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(500);

    public static void Add<T>(IResourceBuilder<T> builder) where T : IApimLocalResource
    {
        if (!builder.ApplicationBuilder.ExecutionContext.IsRunMode) return;

        var gateway = builder.Resource;
        builder.ApplicationBuilder.Eventing.Subscribe<BeforeStartEvent>((started, cancellationToken) =>
        {
            var stopping = started.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
            var logger = started.Services.GetRequiredService<ResourceLoggerService>().GetLogger(gateway);
            var notifications = started.Services.GetRequiredService<ResourceNotificationService>();
            // Runs until the AppHost stops, and follows the gateway through restarts from the dashboard.
            _ = Task.Run(() => WatchAsync(gateway, notifications, logger, stopping), CancellationToken.None);
            // Stopping can end the process before the watch finishes, so this removes the entry too.
            stopping.Register(() => Remove(gateway, logger));
            return Task.CompletedTask;
        });
    }

    private static async Task WatchAsync(IApimLocalResource gateway, ResourceNotificationService notifications, ILogger logger, CancellationToken stopping)
    {
        string? current = null;
        CancellationTokenSource? publish = null;
        try
        {
            await foreach (var change in notifications.WatchAsync(stopping))
            {
                if (!ReferenceEquals(change.Resource, gateway)) continue;

                // A restart replaces the instance, or runs the same one again after another state.
                var containerId = change.Snapshot.Properties.FirstOrDefault(p => p.Name == ContainerIdProperty)?.Value?.ToString();
                var instance = change.Snapshot.State?.Text == KnownResourceStates.Running ? $"{change.ResourceId}|{change.Snapshot.StartTimeStamp:O}|{containerId}" : null;
                if (instance == current) continue;
                current = instance;

                publish?.Cancel();
                publish?.Dispose();
                publish = null;
                if (instance is null)
                {
                    Remove(gateway, logger);
                    continue;
                }

                publish = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                _ = PublishAsync(gateway, containerId, logger, publish.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            publish?.Cancel();
            publish?.Dispose();
        }
    }

    /// <summary>
    /// Waits for the gateway to answer, then writes its entry. This doesn't wait for the gateway to be healthy:
    /// attaching is how you see what's wrong with a configuration that doesn't load.
    /// </summary>
    private static async Task PublishAsync(IApimLocalResource gateway, string? containerId, ILogger logger, CancellationToken cancellationToken)
    {
        if (DiscoveryFile.PathFor(gateway.Settings.ArtifactsPath) is not { } file) return;
        try
        {
            var info = await InfoAsync(
                token => ApimLocalCommands.SendAsync(gateway, HttpMethod.Get, GatewayContract.Endpoints.Info, body: null, token), logger, cancellationToken);
            // The gateway reports its own process ID, because "dotnet run" and the tool start it as a child process.
            var processId = info.TryGetProperty("processId", out var id) && id.TryGetInt32(out var value) ? value : (int?)null;
            DiscoveryFile.Upsert(file, await EntryAsync(gateway, processId, containerId, cancellationToken), cancellationToken);
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            // The gateway works without the file; only attaching from an editor needs it.
            logger.LogWarning(exception, "Couldn't write {File}, so editors can't find this gateway.", file);
        }
    }

    /// <summary>Asks for the gateway's info until it answers. A request that times out is tried again, and logged once.</summary>
    internal static async Task<JsonElement> InfoAsync(
        Func<CancellationToken, Task<(bool Ok, int Status, JsonElement? Body)>> send, ILogger logger, CancellationToken cancellationToken)
    {
        var warned = false;
        while (true)
        {
            try
            {
                if (await send(cancellationToken) is { Ok: true, Body: { } body }) return body;
            }
            catch (HttpRequestException) { }
            catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                if (!warned) logger.LogWarning("The gateway is running but isn't answering, so editors can't find it yet. Still trying.");
                warned = true;
            }
            await Task.Delay(RetryDelay, cancellationToken);
        }
    }

    private static async Task<DiscoveryEntry> EntryAsync(IApimLocalResource gateway, int? processId, string? containerId, CancellationToken cancellationToken)
    {
        var container = gateway is ContainerResource;
        return new DiscoveryEntry
        {
            Name = gateway.Name,
            Url = (await gateway.HttpEndpoint.GetValueAsync(cancellationToken))!.TrimEnd('/'),
            ManagementKey = await gateway.ManagementKey.GetValueAsync(cancellationToken),
            Mode = container ? "container" : gateway is ApimLocalExecutableResource { ProjectPath: not null } ? "project" : "tool",
            ProcessId = container ? null : processId,
            ContainerId = container ? containerId : null,
            ArtifactsPath = gateway.Settings.ArtifactsPath,
            SettingsPath = gateway.Settings.SettingsFilePath,
            OverridesPath = gateway.Settings.OverridesPath,
            AppHostProcessId = Environment.ProcessId,
        };
    }

    private static void Remove(IApimLocalResource gateway, ILogger logger)
    {
        if (DiscoveryFile.PathFor(gateway.Settings.ArtifactsPath) is not { } file) return;
        try { DiscoveryFile.Remove(file, gateway.Name, Environment.ProcessId); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(exception, "Couldn't remove this gateway from {File}.", file);
        }
    }
}

/// <summary>One gateway in <c>.apim-local/aspire.json</c>. Paths are the host's, whatever the gateway sees.</summary>
internal sealed record DiscoveryEntry
{
    public required string Name { get; init; }
    public required string Url { get; init; }
    public string? ManagementKey { get; init; }
    /// <summary><c>container</c>, <c>tool</c>, or <c>project</c>.</summary>
    public required string Mode { get; init; }
    /// <summary>The gateway's process, unless it runs in a container.</summary>
    public int? ProcessId { get; init; }
    public string? ContainerId { get; init; }
    public string? ArtifactsPath { get; init; }
    public string? SettingsPath { get; init; }
    public string? OverridesPath { get; init; }
    /// <summary>The AppHost that wrote the entry. If it's gone, the entry is stale.</summary>
    public required int AppHostProcessId { get; init; }
}

/// <summary>Reads and writes <c>.apim-local/aspire.json</c>, which several gateways and AppHosts can share.</summary>
internal static class DiscoveryFile
{
    /// <summary>Increase this only for changes that break readers, such as a removed or renamed field.</summary>
    internal const int Version = 1;

    /// <summary>Covers the file, its lock, and the temporary file it's written to.</summary>
    private const string IgnoreRule = "aspire.*";

    private static readonly Lock Gate = new();
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private sealed record Contents(int Version, List<DiscoveryEntry> Gateways);

    /// <summary>The file for an artifacts folder: in <c>.apim-local</c> next to it, where the gateway keeps generated code.</summary>
    public static string? PathFor(string? artifactsPath)
    {
        if (artifactsPath is null) return null;
        var artifacts = Path.TrimEndingDirectorySeparator(artifactsPath);
        return Path.Combine(Path.GetDirectoryName(artifacts) ?? artifacts, ".apim-local", "aspire.json");
    }

    public static void Upsert(string file, DiscoveryEntry entry, CancellationToken cancellationToken = default)
    {
        lock (Gate)
        {
            using var held = Hold(file);
            // The gateway may have stopped while this waited; its removal must win.
            cancellationToken.ThrowIfCancellationRequested();
            var entries = Read(file).Where(e => !Same(e, entry.Name, entry.AppHostProcessId) && IsRunning(e.AppHostProcessId)).Append(entry).ToList();
            Write(file, entries);
        }
    }

    public static void Remove(string file, string name, int appHostProcessId)
    {
        lock (Gate)
        {
            using var held = Hold(file);
            if (!File.Exists(file)) return;
            var entries = Read(file).Where(e => !Same(e, name, appHostProcessId) && IsRunning(e.AppHostProcessId)).ToList();
            if (entries.Count == 0) File.Delete(file);
            else Write(file, entries);
        }
    }

    public static IReadOnlyList<DiscoveryEntry> Read(string file)
    {
        try { return JsonSerializer.Deserialize<Contents>(File.ReadAllText(file), Json) is { Version: Version, Gateways: { } gateways } ? gateways : []; }
        catch (Exception exception) when (exception is JsonException or FileNotFoundException or DirectoryNotFoundException) { return []; }
    }

    /// <summary>
    /// Keeps other AppHosts from changing the file between this one's read and write. The lock file stays behind,
    /// because deleting it could let two AppHosts hold different locks. The system releases the lock if this process ends.
    /// </summary>
    private static FileStream Hold(string file)
    {
        var folder = Path.GetDirectoryName(file)!;
        Directory.CreateDirectory(folder);
        var waited = Stopwatch.StartNew();
        FileStream held;
        while (true)
        {
            try
            {
                held = new FileStream(LockFor(file), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                break;
            }
            catch (IOException) when (waited.Elapsed < LockTimeout) { Thread.Sleep(20); }
        }

        try
        {
            // Protect the key, lock, and temporary file before any secret is written.
            EnsureIgnored(folder);
            return held;
        }
        catch
        {
            held.Dispose();
            throw;
        }
    }

    internal static string LockFor(string file) => Path.ChangeExtension(file, ".lock");

    private static void Write(string file, List<DiscoveryEntry> entries)
    {
        // Written whole and then moved into place, so a reader never sees half a file. Only you can read it.
        var temporary = $"{file}.{Environment.ProcessId}.tmp";
        File.Delete(temporary);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(temporary, options)) JsonSerializer.Serialize(stream, new Contents(Version, entries), Json);
        File.Move(temporary, file, overwrite: true);
    }

    private static void EnsureIgnored(string folder)
    {
        var ignore = Path.Combine(folder, ".gitignore");
        var existing = File.Exists(ignore) ? File.ReadAllText(ignore) : "";
        var lastRule = existing.Split('\n').Select(line => line.TrimEnd('\r'))
            .LastOrDefault(line => line.Length > 0 && !line.StartsWith('#'));
        if (lastRule is "*" or IgnoreRule) return;

        var separator = existing.Length > 0 && !existing.EndsWith('\n') ? "\n" : "";
        File.AppendAllText(ignore, separator + IgnoreRule + "\n");
    }

    private static bool Same(DiscoveryEntry entry, string name, int appHostProcessId)
        => entry.AppHostProcessId == appHostProcessId && string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase);

    private static bool IsRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException) { return false; }
        // Some other user's process has this ID; it's running as far as anyone can tell.
        catch (System.ComponentModel.Win32Exception) { return true; }
    }
}
