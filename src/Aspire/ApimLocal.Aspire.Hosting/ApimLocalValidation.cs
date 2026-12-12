using System.Diagnostics;
using System.Runtime.CompilerServices;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using Microsoft.Extensions.Logging;

// The pipeline API behind "aspire do" is experimental in Aspire 13.6. Everything that touches it is in this file,
// and ApimLocalBuilderExtensions calls in through TryAdd, so a later Aspire that changes the API drops the step
// instead of breaking the gateway.
#pragma warning disable ASPIREPIPELINES001

namespace Aspire.Hosting;

/// <summary>
/// The <c>apim-local-validate</c> step for <c>aspire do</c>: runs <c>apim-local validate</c> on each gateway's
/// artifacts, the way that gateway runs (the image, the tool, or the project), and fails with each error's file
/// and line. <c>deploy</c> requires it, so a broken policy expression stops a deployment before it starts.
/// </summary>
internal static class ApimLocalValidation
{
    public const string StepName = "apim-local-validate";

    /// <summary>Stand-in URLs for endpoints, which don't exist until the app runs. Validation never calls them.</summary>
    private const string PlaceholderUrl = "http://localhost";

    private static readonly ConditionalWeakTable<IDistributedApplicationBuilder, object> Registered = new();

    /// <summary>Adds the step, or logs why it couldn't when this Aspire's pipeline API differs from 13.6's.</summary>
    public static void TryAdd<T>(IResourceBuilder<T> builder) where T : IApimLocalResource
    {
        try
        {
            Add(builder);
        }
        catch (Exception ex) when (ex is MissingMethodException or MissingMemberException or TypeLoadException)
        {
            Trace.TraceWarning($"apim-local: the {StepName} step isn't available with this version of Aspire: {ex.Message}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Add<T>(IResourceBuilder<T> builder) where T : IApimLocalResource
    {
        var app = builder.ApplicationBuilder;

        // One step that every gateway's own step feeds, so "aspire do apim-local-validate" checks them all.
        if (!Registered.TryGetValue(app, out _))
        {
            Registered.Add(app, new object());
            app.Pipeline.AddStep(StepName, _ => Task.CompletedTask, requiredBy: WellKnownPipelineSteps.Deploy);
        }

        var resource = builder.Resource;
        builder.WithPipelineStepFactory($"{StepName}-{resource.Name}",
            context => RunAsync(resource, context),
            requiredBy: new[] { StepName },
            description: $"Validates the APIOps artifacts that the '{resource.Name}' gateway runs.");
    }

    private static async Task RunAsync(IApimLocalResource resource, PipelineStepContext context)
    {
        if (resource.Settings.ArtifactsPath is null)
        {
            context.ReportingStep.Log(LogLevel.Warning, $"'{resource.Name}' has no artifacts folder; nothing to validate.");
            return;
        }

        var environment = await ResolveEnvironmentAsync(resource, context.CancellationToken);
        var start = StartInfo(resource, environment);
        context.ReportingStep.Log(LogLevel.Information, $"Validating {resource.Settings.ArtifactsPath}");

        using var process = new Process { StartInfo = start };
        var lines = new List<string>();
        process.OutputDataReceived += (_, e) => { if (e.Data is { } line) lock (lines) lines.Add(line); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is { } line) lock (lines) lines.Add(line); };
        try
        {
            process.Start();
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"Couldn't start '{start.FileName}' to validate '{resource.Name}': {ex.Message}", ex);
        }
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        await process.WaitForExitAsync(context.CancellationToken);

        foreach (var line in lines.Where(l => !l.StartsWith("::", StringComparison.Ordinal)))
        {
            var level = line.Contains(": error:", StringComparison.Ordinal) || line.StartsWith("Failed:", StringComparison.Ordinal)
                ? LogLevel.Error
                : line.Contains(": warning:", StringComparison.Ordinal) ? LogLevel.Warning : LogLevel.Information;
            context.ReportingStep.Log(level, line);
        }

        if (process.ExitCode != 0)
        {
            var first = lines.FirstOrDefault(l => l.Contains(": error:", StringComparison.Ordinal)) ?? lines.LastOrDefault() ?? "no output";
            throw new InvalidOperationException($"'{resource.Name}' failed validation: {first}");
        }
    }

    /// <summary>
    /// The settings the gateway would get, with parameter values resolved and endpoints replaced by a stand-in,
    /// since validation doesn't start anything they'd point at.
    /// </summary>
    internal static async Task<Dictionary<string, string>> ResolveEnvironmentAsync(IApimLocalResource resource, CancellationToken cancellationToken)
    {
        var raw = new Dictionary<string, object>();
        resource.Settings.WriteTo(raw);

        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in raw)
        {
            resolved[name] = value switch
            {
                string text => text,
                ParameterResource parameter => await parameter.GetValueAsync(cancellationToken) ?? string.Empty,
                _ => PlaceholderUrl,
            };
        }
        return resolved;
    }

    internal static ProcessStartInfo StartInfo(IApimLocalResource resource, IReadOnlyDictionary<string, string> environment)
    {
        var settings = resource.Settings;
        var container = resource is ApimLocalResource;
        string Path(string host) => container ? ApimLocalBuilderExtensions.ContainerPath(host) : host;

        var validateArgs = new List<string> { "validate", "--artifacts", Path(settings.ArtifactsPath!) };
        if (settings.SettingsFilePath is { } file) validateArgs.AddRange(new[] { "--settings", Path(file) });
        if (settings.OverridesPath is { } overrides) validateArgs.AddRange(new[] { "--overrides", Path(overrides) });

        var start = new ProcessStartInfo
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var (name, value) in environment) start.Environment[name] = value;

        switch (resource)
        {
            case ApimLocalResource image:
                start.FileName = Environment.GetEnvironmentVariable("ASPIRE_CONTAINER_RUNTIME") is { Length: > 0 } runtime ? runtime : "docker";
                start.ArgumentList.Add("run");
                start.ArgumentList.Add("--rm");
                foreach (var mount in image.Annotations.OfType<ContainerMountAnnotation>())
                {
                    start.ArgumentList.Add("-v");
                    start.ArgumentList.Add($"{mount.Source}:{mount.Target}:ro");
                }
                // "-e NAME" takes the value from this process's environment, so secrets stay out of the arguments.
                foreach (var name in environment.Keys)
                {
                    start.ArgumentList.Add("-e");
                    start.ArgumentList.Add(name);
                }
                var imageAnnotation = image.Annotations.OfType<ContainerImageAnnotation>().Last();
                start.ArgumentList.Add($"{(imageAnnotation.Registry is { } registry ? registry + "/" : string.Empty)}{imageAnnotation.Image}:{imageAnnotation.Tag ?? "latest"}");
                break;

            case ApimLocalExecutableResource { ProjectPath: { } project }:
                start.FileName = "dotnet";
                foreach (var arg in new[] { "run", "--project", project, "--no-launch-profile", "--" }) start.ArgumentList.Add(arg);
                break;

            case ApimLocalExecutableResource executable:
                start.FileName = executable.Command;
                break;
        }

        foreach (var arg in validateArgs) start.ArgumentList.Add(arg);
        return start;
    }
}
