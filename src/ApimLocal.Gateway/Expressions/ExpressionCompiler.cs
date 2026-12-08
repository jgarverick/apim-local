using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using ApimLocal.Context;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ApimLocal.Expressions;

/// <summary>Globals type for compiled expressions. Exposes <c>context</c> exactly like APIM.</summary>
public sealed class ExpressionGlobals
{
    public GatewayContext context = null!;
}

public sealed class ExpressionCompileException : Exception
{
    public ExpressionCompileException(string location, string code, IEnumerable<string> errors)
        : base($"{location}: expression failed to compile:{Environment.NewLine}  {string.Join(Environment.NewLine + "  ", errors)}{Environment.NewLine}  Code: {Truncate(code)}")
    {
    }

    private static string Truncate(string code)
    {
        var oneLine = code.ReplaceLineEndings(" ").Trim();
        return oneLine.Length > 200 ? oneLine[..200] + "…" : oneLine;
    }
}

/// <summary>
/// Compiles APIM policy expressions (<c>@(...)</c> and <c>@{...}</c>) with Roslyn scripting.
/// Compiled delegates are cached by source text, so hot reloads only compile what changed.
/// </summary>
public sealed class ExpressionCompiler
{
    private static readonly ScriptOptions Options = ScriptOptions.Default
        .WithReferences(
            typeof(object).Assembly,
            typeof(Enumerable).Assembly,
            typeof(Uri).Assembly,
            typeof(System.Text.RegularExpressions.Regex).Assembly,
            typeof(XElement).Assembly,
            typeof(System.Xml.XmlDocument).Assembly,
            typeof(System.Net.WebUtility).Assembly,
            typeof(System.Security.Cryptography.SHA256).Assembly,
            typeof(JObject).Assembly,
            typeof(GatewayContext).Assembly)
        .WithImports(
            "System",
            "System.Collections.Generic",
            "System.Linq",
            "System.Net",
            "System.Security.Cryptography",
            "System.Text",
            "System.Text.RegularExpressions",
            "System.Xml",
            "System.Xml.Linq",
            "Newtonsoft.Json",
            "Newtonsoft.Json.Linq",
            "ApimLocal.Expressions",
            "ApimLocal.Context")
        .WithOptimizationLevel(OptimizationLevel.Release);

    private readonly ConcurrentDictionary<string, Lazy<ScriptRunner<object>>> _cache = new();

    public int CachedCount => _cache.Count;

    /// <summary>Registers an expression for compilation and returns a handle. Call <see cref="CompileAll"/> to compile in parallel.</summary>
    public CompiledExpression Register(string code, string location)
    {
        var lazy = _cache.GetOrAdd(code, c => new Lazy<ScriptRunner<object>>(() => Compile(c, location), LazyThreadSafetyMode.ExecutionAndPublication));
        return new CompiledExpression(code, location, lazy);
    }

    /// <summary>Forces compilation of the given expressions in parallel and returns any compile errors.</summary>
    public static IReadOnlyList<string> CompileAll(IEnumerable<CompiledExpression> expressions)
    {
        var errors = new ConcurrentBag<string>();
        Parallel.ForEach(expressions.DistinctBy(e => e.Code), new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount }, e =>
        {
            try { _ = e.Runner; }
            catch (ExpressionCompileException ex) { errors.Add(ex.Message); }
        });
        return errors.ToList();
    }

    private static ScriptRunner<object> Compile(string code, string location)
    {
        var script = CSharpScript.Create<object>(code, Options, typeof(ExpressionGlobals));
        var diagnostics = script.Compile().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        if (diagnostics.Count > 0)
            throw new ExpressionCompileException(location, code, diagnostics.Select(d => d.GetMessage(CultureInfo.InvariantCulture)));
        return script.CreateDelegate();
    }
}

public sealed class CompiledExpression
{
    private readonly Lazy<ScriptRunner<object>> _runner;

    internal CompiledExpression(string code, string location, Lazy<ScriptRunner<object>> runner)
    {
        Code = code;
        Location = location;
        _runner = runner;
    }

    public string Code { get; }
    public string Location { get; }

    internal ScriptRunner<object> Runner
    {
        get
        {
            try { return _runner.Value; }
            catch (ExpressionCompileException ex) when (!ex.Message.StartsWith(Location, StringComparison.Ordinal))
            {
                // Same code compiled from a different location first; report it against this one too.
                throw new ExpressionCompileException(Location, Code, new[] { ex.Message });
            }
        }
    }

    public async Task<object?> EvaluateAsync(GatewayContext context)
    {
        try
        {
            return await Runner(new ExpressionGlobals { context = context });
        }
        catch (PolicyErrorException) { throw; }
        catch (Exception ex)
        {
            throw new PolicyErrorException("expression", "ExpressionValueEvaluationFailure",
                $"Expression evaluation failed. {ex.GetType().Name}: {ex.Message}", 500, inner: ex);
        }
    }
}

/// <summary>
/// A policy attribute or element value: either a literal string or a compiled expression.
/// </summary>
public sealed class PolicyValue
{
    private readonly string? _literal;
    private readonly CompiledExpression? _expression;

    private PolicyValue(string? literal, CompiledExpression? expression)
    {
        _literal = literal;
        _expression = expression;
    }

    public bool IsExpression => _expression is not null;
    public CompiledExpression? Expression => _expression;

    public static PolicyValue Literal(string value) => new(value, null);

    public static PolicyValue Parse(string raw, ExpressionCompiler compiler, string location, List<CompiledExpression> registry)
    {
        var trimmed = raw.Trim();
        string? code = null;
        if (trimmed.StartsWith("@(", StringComparison.Ordinal) && trimmed.EndsWith(')')) code = trimmed[2..^1];
        else if (trimmed.StartsWith("@{", StringComparison.Ordinal) && trimmed.EndsWith('}')) code = trimmed[2..^1];

        if (code is null) return new PolicyValue(raw, null);

        var expression = compiler.Register(code, location);
        registry.Add(expression);
        return new PolicyValue(null, expression);
    }

    public async Task<object?> EvaluateAsync(GatewayContext context)
        => _expression is null ? _literal : await _expression.EvaluateAsync(context);

    public async Task<string?> EvaluateStringAsync(GatewayContext context) => ToText(await EvaluateAsync(context));

    public async Task<bool> EvaluateBoolAsync(GatewayContext context)
    {
        var value = await EvaluateAsync(context);
        return value switch
        {
            bool b => b,
            string s => bool.TryParse(s.Trim(), out var parsed) && parsed,
            null => false,
            _ => Convert.ToBoolean(value, CultureInfo.InvariantCulture),
        };
    }

    public async Task<int> EvaluateIntAsync(GatewayContext context, int fallback)
    {
        var value = await EvaluateAsync(context);
        return value switch
        {
            null => fallback,
            int i => i,
            string s => int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : fallback,
            _ => Convert.ToInt32(value, CultureInfo.InvariantCulture),
        };
    }

    public static string? ToText(object? value) => value switch
    {
        null => null,
        string s => s,
        bool b => b ? "true" : "false",
        JToken token => token.ToString(Formatting.None),
        byte[] bytes => Encoding.UTF8.GetString(bytes),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };

    public override string ToString() => _expression?.Code ?? _literal ?? string.Empty;
}
