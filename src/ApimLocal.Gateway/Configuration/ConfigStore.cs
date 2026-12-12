using System.Diagnostics;
using ApimLocal.Diagnostics;
using ApimLocal.Expressions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;

namespace ApimLocal.Configuration;

public sealed class GatewayOptions
{
    /// <summary>Path to the APIOps artifacts folder. Relative paths resolve from the working directory.</summary>
    public string ConfigPath { get; set; } = "config";

    /// <summary>Optional APIOps publisher override file, such as <c>configuration.dev.yaml</c>.</summary>
    public string? OverridesPath { get; set; }

    /// <summary>
    /// Local overlay with subscription keys, secret named values, and local backend URLs. When not set, the
    /// gateway uses <c>apim-local.yaml</c> in the artifacts folder, then in its parent folder.
    /// </summary>
    public string? LocalSettingsPath { get; set; }

    /// <summary>Reloads configuration when files in the config folder change.</summary>
    public bool WatchConfig { get; set; } = true;

    /// <summary>Hosts a request echo backend at <c>/_local/echo</c> for trying policies without a real backend.</summary>
    public bool EnableEchoBackend { get; set; } = true;

    /// <summary>
    /// Also checks the config folder for changes every N seconds (0 turns it off). Use this with Docker
    /// bind mounts on Windows and macOS, where file change events often don't reach the container.
    /// </summary>
    public int PollIntervalSeconds { get; set; }

    /// <summary>
    /// Compiles expressions without optimizations, so locals stay visible in the debugger. Turn off to
    /// measure performance closer to a release build.
    /// </summary>
    public bool DebugExpressions { get; set; } = true;

    /// <summary>
    /// Folder for generated expression sources. When not set, the gateway uses <c>.apim-local/generated</c>
    /// next to the artifacts folder.
    /// </summary>
    public string? GeneratedPath { get; set; }

    /// <summary>
    /// Where debuggers show expression code: <c>generated</c> (the default) steps through the generated .g.cs
    /// files, and <c>policy</c> steps through the policy XML files, so you set breakpoints in policy.xml.
    /// With <c>policy</c>, your editor must allow breakpoints in XML files.
    /// </summary>
    public string ExpressionSourceMapping { get; set; } = "generated";

    /// <summary>
    /// When set, management endpoints require this key in the <c>X-ApimLocal-Key</c> header. Tools that
    /// start the gateway generate one; pass it in the <c>Gateway__ManagementKey</c> environment variable
    /// rather than on the command line, where other processes can read it.
    /// </summary>
    [JsonIgnore]
    public string? ManagementKey { get; set; }

    /// <summary>Accepts self-signed backend certificates. Fine for local development; don't use it elsewhere.</summary>
    public bool AllowUntrustedBackendCertificates { get; set; } = true;

    /// <summary>Adds an <c>x-apim-local-trace</c> response header that lists the executed policies.</summary>
    public bool EmitTraceHeader { get; set; } = true;
}

/// <summary>Holds the current snapshot and reloads it when the config folder changes.</summary>
public sealed class ConfigStore : IHostedService, IDisposable
{
    private readonly ConfigLoader _loader;
    private readonly GatewayOptions _options;
    private readonly ILogger<ConfigStore> _logger;
    private readonly RequestLog _log;
    private readonly ExpressionCompiler _compiler;
    private readonly SemaphoreSlim _reloadLock = new(1, 1);
    private FileSystemWatcher? _watcher;
    private Timer? _debounce;

    private readonly IConfiguration _configuration;

    public ConfigStore(ConfigLoader loader, IOptions<GatewayOptions> options, RequestLog log, ExpressionCompiler compiler, ILogger<ConfigStore> logger,
        IConfiguration configuration)
    {
        _configuration = configuration;
        _compiler = compiler;
        _log = log;
        _loader = loader;
        _options = options.Value;
        _logger = logger;
    }

    public GatewaySnapshot Current { get; private set; } = GatewaySnapshot.Empty;
    public IReadOnlyList<string> LoadErrors { get; private set; } = Array.Empty<string>();

    /// <summary>True once any load has succeeded, even if a later reload failed and the previous configuration is still active.</summary>
    public bool HasLoaded { get; private set; }

    /// <summary>The load errors with their locations, for tools such as the VS Code extension.</summary>
    public IReadOnlyList<ConfigDiagnostic> LoadDiagnostics { get; private set; } = Array.Empty<ConfigDiagnostic>();
    public string ConfigRoot => Path.GetFullPath(_options.ConfigPath);

    public ConfigSources ResolveSources()
    {
        var local = _options.LocalSettingsPath;
        if (string.IsNullOrEmpty(local))
        {
            local = new[] { Path.Combine(ConfigRoot, "apim-local.yaml"), Path.Combine(Path.GetDirectoryName(ConfigRoot) ?? ConfigRoot, "apim-local.yaml") }
                .FirstOrDefault(File.Exists);
        }
        var overrides = string.IsNullOrEmpty(_options.OverridesPath) ? null : Path.GetFullPath(_options.OverridesPath);
        return new ConfigSources(ConfigRoot, overrides, local is null ? null : Path.GetFullPath(local), ConfigurationSettings.Read(_configuration));
    }

    /// <summary>Files outside the artifacts folder that also trigger a reload.</summary>
    private IEnumerable<string> ExtraFiles()
    {
        if (!string.IsNullOrEmpty(_options.OverridesPath)) yield return Path.GetFullPath(_options.OverridesPath);
        yield return string.IsNullOrEmpty(_options.LocalSettingsPath)
            ? Path.Combine(Path.GetDirectoryName(ConfigRoot) ?? ConfigRoot, "apim-local.yaml")
            : Path.GetFullPath(_options.LocalSettingsPath);
    }

    private readonly List<FileSystemWatcher> _extraWatchers = new();

    /// <summary>Generated expression sources never trigger a reload, even if they live inside the artifacts folder.</summary>
    private bool IsGenerated(string path) => Path.GetFullPath(path).StartsWith(_compiler.GeneratedRoot, StringComparison.Ordinal);

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await ReloadAsync("startup");

        if (_options.WatchConfig && Directory.Exists(ConfigRoot))
        {
            _debounce = new Timer(_ => _ = ReloadAsync("file change"), null, Timeout.Infinite, Timeout.Infinite);
            _watcher = new FileSystemWatcher(ConfigRoot)
            {
                IncludeSubdirectories = true,
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                EnableRaisingEvents = true,
            };
            FileSystemEventHandler onChange = (_, e) =>
            {
                if (!IsGenerated(e.FullPath)) _debounce.Change(400, Timeout.Infinite);
            };
            _watcher.Changed += onChange;
            _watcher.Created += onChange;
            _watcher.Deleted += onChange;
            _watcher.Renamed += (_, e) =>
            {
                if (!IsGenerated(e.FullPath)) _debounce.Change(400, Timeout.Infinite);
            };

            foreach (var file in ExtraFiles().Where(f => !f.StartsWith(ConfigRoot, StringComparison.Ordinal)))
            {
                var dir = Path.GetDirectoryName(file);
                if (dir is null || !Directory.Exists(dir)) continue;
                var extra = new FileSystemWatcher(dir, Path.GetFileName(file)) { EnableRaisingEvents = true };
                extra.Changed += onChange;
                extra.Created += onChange;
                extra.Deleted += onChange;
                _extraWatchers.Add(extra);
            }
            _logger.LogInformation("Watching {ConfigRoot} for changes", ConfigRoot);
        }

        if (_options.PollIntervalSeconds > 0)
        {
            var interval = TimeSpan.FromSeconds(_options.PollIntervalSeconds);
            _lastFingerprint = Fingerprint();
            _poll = new Timer(_ =>
            {
                var fingerprint = Fingerprint();
                if (fingerprint == _lastFingerprint) return;
                _lastFingerprint = fingerprint;
                _ = ReloadAsync("poll");
            }, null, interval, interval);
            _logger.LogInformation("Polling {ConfigRoot} every {Seconds}s", ConfigRoot, _options.PollIntervalSeconds);
        }
    }

    private Timer? _poll;
    private string _lastFingerprint = string.Empty;

    private string Fingerprint()
    {
        if (!Directory.Exists(ConfigRoot)) return string.Empty;
        var files = Directory.GetFiles(ConfigRoot, "*", SearchOption.AllDirectories).Where(f => !IsGenerated(f))
            .Concat(ExtraFiles().Where(File.Exists)).Order(StringComparer.Ordinal)
            .Select(f => { var info = new FileInfo(f); return $"{f}|{info.Length}|{info.LastWriteTimeUtc.Ticks}"; });
        return string.Join("\n", files);
    }

    public async Task ReloadAsync(string reason)
    {
        await _reloadLock.WaitAsync();
        using var activity = ApimLocal.Diagnostics.GatewayTelemetry.Source.StartActivity("apim-local reload");
        activity?.SetTag("apim_local.reload.reason", reason);
        try
        {
            var stopwatch = Stopwatch.StartNew();
            var sources = ResolveSources();
            var snapshot = await Task.Run(() => _loader.Load(sources));
            var previous = Current;
            Current = snapshot;

            // Free the previous generation of compiled expressions. In-flight requests finish on it first.
            if (previous.Expressions is { } old && !ReferenceEquals(old, snapshot.Expressions))
            {
                old.Unload();
                _logger.LogDebug("Unloading expressions generation {Generation}", old.Generation);

                // Collectible contexts are freed by the GC. Nudge it once requests on the old code have drained.
                _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ =>
                {
                    GC.Collect();
                    GC.WaitForPendingFinalizers();
                    GC.Collect();
                    old.DeleteFiles();
                }, TaskScheduler.Default);
            }
            LoadErrors = Array.Empty<string>();
            LoadDiagnostics = Array.Empty<ConfigDiagnostic>();
            HasLoaded = true;

            _logger.LogInformation(
                "Config loaded ({Reason}) in {Elapsed}ms: {ApiCount} API(s), {OperationCount} operation(s), {ExpressionCount} expression(s)",
                reason, stopwatch.ElapsedMilliseconds, snapshot.Apis.Count, snapshot.Apis.Sum(a => a.Operations.Count), snapshot.ExpressionCount);
            if (snapshot.ExpressionsReused) _logger.LogInformation("  expressions unchanged; reused generation {Generation}", snapshot.Expressions?.Generation);
            foreach (var source in snapshot.Sources) _logger.LogInformation("  source: {Source}", source);

            foreach (var api in snapshot.Apis)
            {
                foreach (var op in api.Operations)
                    _logger.LogInformation("  {Method,-7} {Prefix}{Template}  →  {ApiId}/{OperationId}{Version}", op.Method, api.RoutePrefix, op.UrlTemplate, api.Id, op.Id,
                        api.VersioningScheme is VersioningScheme.Header or VersioningScheme.Query ? $"  ({api.VersioningScheme.ToString().ToLowerInvariant()} {api.Version})" : string.Empty);
            }
            foreach (var warning in snapshot.Warnings) _logger.LogWarning("{Warning}", warning);
        }
        catch (ConfigLoadException ex)
        {
            LoadErrors = ex.Errors;
            LoadDiagnostics = ex.Diagnostics;
            _logger.LogError("Config reload ({Reason}) failed; {Behavior}:{NewLine}{Errors}",
                reason, Current == GatewaySnapshot.Empty ? "no configuration is active" : "keeping the previous configuration",
                Environment.NewLine, string.Join(Environment.NewLine, ex.Errors.Select(e => "  • " + e)));
        }
        catch (Exception ex)
        {
            LoadErrors = new[] { ex.Message };
            LoadDiagnostics = new[] { new ConfigDiagnostic { Message = ex.Message, Text = ex.Message } };
            _logger.LogError(ex, "Config reload ({Reason}) failed", reason);
        }
        finally
        {
            var ok = LoadErrors.Count == 0;
            activity?.SetTag("apim_local.reload.errors", LoadErrors.Count);
            if (!ok) activity?.SetStatus(ActivityStatusCode.Error, $"{LoadErrors.Count} configuration error(s)");
            ApimLocal.Diagnostics.GatewayTelemetry.Reloads.Add(1, new KeyValuePair<string, object?>("apim_local.reload.succeeded", ok));
            _reloadLock.Release();
            _log.Publish("config", new Newtonsoft.Json.Linq.JObject
            {
                ["reason"] = reason,
                ["generation"] = Current.Expressions?.Generation,
                ["ok"] = LoadErrors.Count == 0,
                ["errors"] = LoadErrors.Count,
            }.ToString(Newtonsoft.Json.Formatting.None));
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _watcher?.Dispose();
        _debounce?.Dispose();
        _poll?.Dispose();
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        _watcher?.Dispose();
        _debounce?.Dispose();
        _poll?.Dispose();
        _reloadLock.Dispose();
    }
}
