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

        var resolvedEnvironment = await ResolveEnvironmentDetailsAsync(resource, context.CancellationToken);
        var containerName = resource is ApimLocalResource ? $"apim-local-validation-{Guid.NewGuid():N}" : null;
        var start = StartInfo(resource, resolvedEnvironment.Values, containerName, resolvedEnvironment.OmittedVariables);
        context.ReportingStep.Log(LogLevel.Information, $"Validating {resource.Settings.ArtifactsPath}");

        using var process = new Process { StartInfo = start };
        var lines = new List<string>();
        process.OutputDataReceived += (_, e) => { if (e.Data is { } line) lock (lines) lines.Add(line); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is { } line) lock (lines) lines.Add(line); };
        var processStarted = false;
        var processExitedNormally = false;
        Exception? validationFailure = null;
        try
        {
            process.Start();
            processStarted = true;
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException($"Couldn't start '{start.FileName}' to validate '{resource.Name}': {ex.Message}", ex);
        }
        try
        {
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            await WaitForExitAsync(process, context.CancellationToken);
            processExitedNormally = true;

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
        catch (Exception ex)
        {
            validationFailure = ex;
            throw;
        }
        finally
        {
            // Docker's --rm handles normal completion. If the client was interrupted, remove by name to
            // stop the container that can outlive the killed docker process.
            if (processStarted && !processExitedNormally)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                }
                catch (Exception ex)
                {
                    context.ReportingStep.Log(LogLevel.Error, $"Couldn't terminate validation process '{start.FileName}': {ex.Message}");
                }
                try
                {
                    await process.WaitForExitAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    context.ReportingStep.Log(LogLevel.Error, $"Couldn't wait for validation process '{start.FileName}' to exit: {ex.Message}");
                }

                if (containerName is not null)
                {
                    try
                    {
                        await RemoveValidationContainerAsync(start.FileName, containerName);
                    }
                    catch (Exception ex) when (validationFailure is not null)
                    {
                        context.ReportingStep.Log(LogLevel.Error, $"Couldn't remove validation container '{containerName}': {ex.Message}");
                    }
                }
            }
        }
    }

    internal static async Task WaitForExitAsync(Process process, CancellationToken cancellationToken)
    {
        try
        {
            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (!process.HasExited)
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (InvalidOperationException) when (process.HasExited)
                {
                }
            }

            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
    }

    private static async Task RemoveValidationContainerAsync(string runtime, string containerName)
    {
        using var process = Process.Start(ContainerRemovalStartInfo(runtime, containerName))
            ?? throw new InvalidOperationException($"Couldn't start '{runtime}' to remove validation container '{containerName}'.");
        var standardError = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(CancellationToken.None);
        var error = await standardError;
        if (process.ExitCode != 0
            && !error.Contains("no such container", StringComparison.OrdinalIgnoreCase)
            && !error.Contains("no container with name", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"'{runtime} rm --force {containerName}' failed with exit code {process.ExitCode}: {error.Trim()}");
        }
    }

    internal static ProcessStartInfo ContainerRemovalStartInfo(string runtime, string containerName)
    {
        var start = new ProcessStartInfo
        {
            FileName = runtime,
            UseShellExecute = false,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("rm");
        start.ArgumentList.Add("--force");
        start.ArgumentList.Add(containerName);
        return start;
    }

    /// <summary>
    /// The settings the gateway would get, with parameter values resolved and endpoints replaced by a stand-in,
    /// since validation doesn't start anything they'd point at. Environment callbacks run in order, just as
    /// Aspire builds the resource environment, so later callbacks can override earlier settings.
    /// </summary>
    internal static async Task<Dictionary<string, string>> ResolveEnvironmentAsync(IApimLocalResource resource, CancellationToken cancellationToken)
        => (await ResolveEnvironmentDetailsAsync(resource, cancellationToken)).Values;

    internal static async Task<ResolvedEnvironment> ResolveEnvironmentDetailsAsync(IApimLocalResource resource, CancellationToken cancellationToken)
    {
        var raw = new Dictionary<string, object>();
        var executionContext = new DistributedApplicationExecutionContext(DistributedApplicationOperation.Run);
        var callbackContext = new EnvironmentCallbackContext(executionContext, resource, raw, cancellationToken);
        foreach (var callback in resource.Annotations.OfType<EnvironmentCallbackAnnotation>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await callback.Callback(callbackContext);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    $"Couldn't evaluate environment callback '{callback.Callback.Method.Name}' for '{resource.Name}' during validation.", ex);
            }
        }

        var resolved = new Dictionary<string, string>(StringComparer.Ordinal);
        var omitted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, value) in raw)
        {
            if (value is null)
            {
                omitted.Add(name);
                continue;
            }
            try
            {
                resolved[name] = await ResolveEnvironmentValueAsync(value, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException($"Couldn't resolve environment variable '{name}' for validation.", ex);
            }
        }
        return new ResolvedEnvironment(resolved, omitted);
    }

    internal sealed record ResolvedEnvironment(Dictionary<string, string> Values, HashSet<string> OmittedVariables);

    private static async Task<string> ResolveEnvironmentValueAsync(object? value, CancellationToken cancellationToken)
    {
        if (value is null) return string.Empty;
        if (value is string text) return text;
        if (value is EndpointReference or EndpointReferenceExpression) return PlaceholderUrl;
        if (value is ReferenceExpression expression)
        {
            if (!IsEndpointDependent(expression))
                return await expression.GetValueAsync(cancellationToken) ?? string.Empty;
            return await ResolveReferenceExpressionAsync(expression, cancellationToken);
        }

        if (value is IValueProvider provider)
        {
            if (IsEndpointDependent(provider))
            {
                await ResolveNonEndpointReferencesAsync(provider, cancellationToken);
                return PlaceholderUrl;
            }
            return await provider.GetValueAsync(cancellationToken) ?? string.Empty;
        }

        throw new InvalidOperationException($"Can't resolve environment value of type '{value.GetType().FullName}' for validation.");
    }

    private static async Task ResolveNonEndpointReferencesAsync(object value, CancellationToken cancellationToken)
        => await ResolveNonEndpointReferencesAsync(
            value,
            cancellationToken,
            new HashSet<object>(ReferenceEqualityComparer.Instance));

    private static async Task ResolveNonEndpointReferencesAsync(
        object value,
        CancellationToken cancellationToken,
        HashSet<object> visited)
    {
        if (!visited.Add(value)) return;
        if (value is ReferenceExpression expression)
        {
            await ResolveReferenceExpressionAsync(expression, cancellationToken);
            return;
        }
        if (value is not IValueWithReferences withReferences) return;

        foreach (var reference in withReferences.References)
        {
            if (reference is IValueProvider provider)
            {
                if (IsEndpointDependent(provider))
                    await ResolveNonEndpointReferencesAsync(provider, cancellationToken, visited);
                else
                    await ResolveEnvironmentValueAsync(provider, cancellationToken);
            }
            else
            {
                await ResolveNonEndpointReferencesAsync(reference, cancellationToken, visited);
            }
        }
    }

    private static async Task<string> ResolveReferenceExpressionAsync(ReferenceExpression expression, CancellationToken cancellationToken)
    {
        if (expression.IsConditional)
        {
            if (expression.Condition is null || expression.WhenTrue is null || expression.WhenFalse is null)
                throw new InvalidOperationException("Can't resolve an incomplete conditional environment expression for validation.");
            if (IsEndpointDependent(expression.Condition))
                return PlaceholderUrl;

            var condition = await expression.Condition.GetValueAsync(cancellationToken) ?? string.Empty;
            var selected = string.Equals(condition, expression.MatchValue, StringComparison.OrdinalIgnoreCase)
                ? expression.WhenTrue
                : expression.WhenFalse;
            return await ResolveReferenceExpressionAsync(selected, cancellationToken);
        }

        var values = new object[expression.ValueProviders.Count];
        for (var index = 0; index < expression.ValueProviders.Count; index++)
        {
            var provider = expression.ValueProviders[index];
            var resolved = await ResolveEnvironmentValueAsync(provider, cancellationToken);
            values[index] = expression.StringFormats[index] switch
            {
                null => resolved,
                "uri" => Uri.EscapeDataString(resolved),
                var format => throw new InvalidOperationException($"Unsupported Aspire reference-expression format '{format}'."),
            };
        }
        return string.Format(System.Globalization.CultureInfo.InvariantCulture, expression.Format, values);
    }

    private static bool IsEndpointDependent(object value)
        => IsEndpointDependent(value, new HashSet<object>(ReferenceEqualityComparer.Instance));

    private static bool IsEndpointDependent(object value, HashSet<object> visited)
    {
        if (!visited.Add(value)) return false;
        return value switch
        {
            EndpointReference or EndpointReferenceExpression => true,
            ReferenceExpression expression =>
                expression.ValueProviders.Any(provider => IsEndpointDependent(provider, visited))
                || expression.Condition is not null && IsEndpointDependent(expression.Condition, visited)
                || expression.WhenTrue is not null && IsEndpointDependent(expression.WhenTrue, visited)
                || expression.WhenFalse is not null && IsEndpointDependent(expression.WhenFalse, visited)
                || expression is IValueWithReferences expressionReferences
                    && expressionReferences.References.Any(reference => IsEndpointDependent(reference, visited)),
            IValueWithReferences references => references.References.Any(reference => IsEndpointDependent(reference, visited)),
            _ => false,
        };
    }

    internal static ProcessStartInfo StartInfo(
        IApimLocalResource resource,
        IReadOnlyDictionary<string, string> environment,
        string? containerName = null,
        IEnumerable<string>? omittedEnvironmentVariables = null)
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
        if (omittedEnvironmentVariables is not null)
        {
            foreach (var name in omittedEnvironmentVariables) start.Environment.Remove(name);
        }

        switch (resource)
        {
            case ApimLocalResource image:
                start.FileName = Environment.GetEnvironmentVariable("ASPIRE_CONTAINER_RUNTIME") is { Length: > 0 } runtime ? runtime : "docker";
                start.ArgumentList.Add("run");
                start.ArgumentList.Add("--rm");
                if (containerName is not null)
                {
                    start.ArgumentList.Add("--name");
                    start.ArgumentList.Add(containerName);
                }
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
