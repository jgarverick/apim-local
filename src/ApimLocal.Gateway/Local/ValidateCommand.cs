using ApimLocal.Configuration;

namespace ApimLocal.Local;

/// <summary>
/// <c>apim-local validate</c>: loads the artifacts, settings, and overrides the way the gateway does,
/// compiles every policy expression, prints each problem with its file and line, and exits <c>1</c> on
/// any error. Nothing listens on a port, so it runs anywhere CI does.
/// </summary>
public static class ValidateCommand
{
    public const string Name = "validate";

    /// <summary>True when the first argument is <c>validate</c>; removes it so the remaining options parse as usual.</summary>
    public static bool TryTake(ref string[] args)
    {
        if (args.Length == 0 || !string.Equals(args[0], Name, StringComparison.OrdinalIgnoreCase)) return false;
        args = args[1..];
        return true;
    }

    /// <summary>Keeps the gateway's own startup logs out of the output, and generated sources out of the repository.</summary>
    public static void Configure(WebApplicationBuilder builder)
    {
        builder.Logging.ClearProviders();
        if (string.IsNullOrEmpty(builder.Configuration["Gateway:GeneratedPath"]))
        {
            builder.Configuration["Gateway:GeneratedPath"] =
                Path.Combine(Path.GetTempPath(), "apim-local-validate", Environment.ProcessId.ToString());
        }
    }

    public static int Run(IServiceProvider services, TextWriter output, TextWriter errorOutput)
    {
        var store = services.GetRequiredService<ConfigStore>();
        var loader = services.GetRequiredService<ConfigLoader>();
        var sources = store.ResolveSources();
        var annotate = string.Equals(Environment.GetEnvironmentVariable("GITHUB_ACTIONS"), "true", StringComparison.OrdinalIgnoreCase);

        output.WriteLine($"Validating {sources.ArtifactsRoot}");
        if (sources.LocalSettingsPath is { } settings) output.WriteLine($"  settings:  {settings}");
        if (sources.OverridesPath is { } overrides) output.WriteLine($"  overrides: {overrides}");

        try
        {
            var snapshot = loader.Load(sources with { StrictValidation = true });
            foreach (var warning in snapshot.WarningDiagnostics)
                Write(output, warning, sources.ArtifactsRoot, annotate);

            output.WriteLine(
                $"OK: {snapshot.Apis.Count} API(s), {snapshot.Apis.Sum(a => a.Operations.Count)} operation(s), " +
                $"{snapshot.ExpressionCount} expression(s), {snapshot.Warnings.Count} warning(s).");
            snapshot.Expressions?.Unload();
            return 0;
        }
        catch (ConfigLoadException ex)
        {
            foreach (var warning in ex.WarningDiagnostics) Write(output, warning, sources.ArtifactsRoot, annotate);
            foreach (var diagnostic in ex.Diagnostics) Write(errorOutput, diagnostic, sources.ArtifactsRoot, annotate);
            errorOutput.WriteLine($"Failed: {ex.Errors.Count} error(s).");
            return 1;
        }
        finally
        {
            TryDelete(services.GetRequiredService<Expressions.ExpressionCompiler>().GeneratedRoot);
        }
    }

    /// <summary>
    /// Writes <c>file:line:column: severity: message</c>, which editors and most CI systems link to the
    /// file. On GitHub Actions, also writes a workflow command so the problem shows on the pull request.
    /// </summary>
    private static void Write(TextWriter writer, ConfigDiagnostic diagnostic, string artifactsRoot, bool annotate)
    {
        var file = DisplayPath(diagnostic.File, artifactsRoot);
        var location = file is null ? string.Empty
            : diagnostic.Line is { } line ? diagnostic.Column is { } column ? $"{file}:{line}:{column}: " : $"{file}:{line}: "
            : $"{file}: ";
        writer.WriteLine($"{location}{diagnostic.Severity}: {diagnostic.Message}");

        if (!annotate) return;
        var properties = new List<string>();
        if (file is not null) properties.Add($"file={Escape(file, property: true)}");
        if (diagnostic.Line is { } l) properties.Add($"line={l}");
        if (diagnostic.Column is { } c) properties.Add($"col={c}");
        var command = diagnostic.Severity == "warning" ? "warning" : "error";
        writer.WriteLine($"::{command}{(properties.Count > 0 ? " " + string.Join(",", properties) : string.Empty)}::{Escape(diagnostic.Message, property: false)}");
    }

    /// <summary>Diagnostics name files relative to the artifacts folder; show them relative to the current folder instead.</summary>
    private static string? DisplayPath(string? file, string artifactsRoot)
    {
        if (string.IsNullOrEmpty(file)) return null;
        var full = Path.IsPathRooted(file) ? file : Path.Combine(artifactsRoot, file);
        if (!File.Exists(full)) return file;
        var relative = Path.GetRelativePath(Directory.GetCurrentDirectory(), full);
        return (relative.StartsWith("..", StringComparison.Ordinal) ? full : relative).Replace('\\', '/');
    }

    private static string Escape(string value, bool property)
    {
        var escaped = value.Replace("%", "%25").Replace("\r", "%0D").Replace("\n", "%0A");
        return property ? escaped.Replace(":", "%3A").Replace(",", "%2C") : escaped;
    }

    private static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder) && folder.Contains("apim-local-validate")) Directory.Delete(folder, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
