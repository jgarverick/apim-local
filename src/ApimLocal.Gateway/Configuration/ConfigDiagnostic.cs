using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace ApimLocal.Configuration;

/// <summary>
/// A configuration error or warning with its location, for tools that place it in an editor
/// (for example the VS Code extension's Problems panel). <see cref="Text"/> is the message as the
/// log and the control surface show it.
/// </summary>
public sealed class ConfigDiagnostic
{
    private static readonly Regex LegacyLocation = new(
        @"^(?<file>(?:[A-Za-z]:)?[^\s:'][^:']*?)(?::(?<line>\d+))?(?: > [^:]+?)?: (?<message>.+)$",
        RegexOptions.Singleline | RegexOptions.CultureInvariant);

    public string Severity { get; set; } = "error";

    /// <summary>
    /// What kind of problem it is: <c>xml-invalid</c>, <c>expression-compile</c>, <c>policy</c>,
    /// <c>named-value</c>, <c>fragment</c>, or <c>config</c> for everything else.
    /// </summary>
    public string Code { get; init; } = "config";

    public string Message { get; init; } = string.Empty;

    /// <summary>The file as the messages name it: relative to the artifacts folder, <c>apim-local.yaml</c>, or a full path.</summary>
    public string? File { get; init; }

    public int? Line { get; init; }
    public int? Column { get; init; }

    /// <summary>For expression compile errors: the generated source file (full path) and line.</summary>
    public string? GeneratedFile { get; init; }

    public int? GeneratedLine { get; init; }

    public string Text { get; init; } = string.Empty;

    /// <summary>Best-effort location for messages written as <c>&lt;file&gt;[:line] [&gt; section &gt; policy]: message</c>.</summary>
    public static ConfigDiagnostic Parse(string text, string severity)
    {
        var m = LegacyLocation.Match(text);
        if (m.Success && LooksLikePath(m.Groups["file"].Value))
        {
            return new ConfigDiagnostic
            {
                Severity = severity,
                File = m.Groups["file"].Value,
                Line = m.Groups["line"].Success ? int.Parse(m.Groups["line"].Value) : null,
                Message = m.Groups["message"].Value,
                Text = text,
            };
        }
        return new ConfigDiagnostic { Severity = severity, Message = text, Text = text };
    }

    private static bool LooksLikePath(string value)
        => value.Contains('/') || value.Contains('\\') || Path.IsPathRooted(value)
           || Regex.IsMatch(value, @"\.(xml|ya?ml|json)$", RegexOptions.IgnoreCase);

    /// <summary>JSON for the management API, with <c>path</c> resolved to a full path where the file is known.</summary>
    public JObject ToJson(ConfigSources sources)
    {
        string? path = null;
        if (File is not null)
        {
            path = Path.IsPathRooted(File) ? File
                : string.Equals(File, "apim-local.yaml", StringComparison.OrdinalIgnoreCase) && sources.LocalSettingsPath is not null ? sources.LocalSettingsPath
                : Path.GetFullPath(Path.Combine(sources.ArtifactsRoot, File));
        }

        return new JObject
        {
            ["severity"] = Severity,
            ["code"] = Code,
            ["message"] = Message,
            ["file"] = File,
            ["path"] = path,
            ["line"] = Line,
            ["column"] = Column,
            ["generatedFile"] = GeneratedFile,
            ["generatedLine"] = GeneratedLine,
        };
    }
}

/// <summary>
/// The loader's error and warning lists. It is still a list of message strings, so existing code keeps
/// adding text, and it also keeps the precise diagnostics that <see cref="DiagnosticExtensions.Report"/> adds.
/// </summary>
public sealed class DiagnosticList : List<string>
{
    private readonly Dictionary<string, ConfigDiagnostic> _precise = new(StringComparer.Ordinal);

    internal void Add(ConfigDiagnostic diagnostic)
    {
        Add(diagnostic.Text);
        _precise.TryAdd(diagnostic.Text, diagnostic);
    }

    /// <summary>One diagnostic per distinct message: the precise one where it was reported, otherwise parsed from the text.</summary>
    public IReadOnlyList<ConfigDiagnostic> ToDiagnostics(string severity)
        => this.Distinct(StringComparer.Ordinal)
            .Select(text =>
            {
                var d = _precise.TryGetValue(text, out var precise) ? precise : ConfigDiagnostic.Parse(text, severity);
                d.Severity = severity;
                return d;
            })
            .ToList();
}

public static class DiagnosticExtensions
{
    /// <summary>Adds a diagnostic with its location. On a plain list, only its text is kept.</summary>
    public static void Report(this List<string> list, ConfigDiagnostic diagnostic)
    {
        if (list is DiagnosticList diagnostics) diagnostics.Add(diagnostic);
        else list.Add(diagnostic.Text);
    }

    public static IReadOnlyList<ConfigDiagnostic> ToDiagnostics(this IEnumerable<string> list, string severity)
        => list is DiagnosticList diagnostics ? diagnostics.ToDiagnostics(severity)
            : list.Distinct(StringComparer.Ordinal).Select(text => ConfigDiagnostic.Parse(text, severity)).ToList();
}
