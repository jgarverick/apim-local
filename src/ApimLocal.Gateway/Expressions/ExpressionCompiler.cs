using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using ApimLocal.Configuration;
using ApimLocal.Context;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace ApimLocal.Expressions;

/// <summary>
/// Compiles APIM policy expressions (<c>@(...)</c> and <c>@{...}</c>) into one assembly per configuration.
/// <list type="bullet">
/// <item>Each policy file gets its own generated source file under the generated folder, with one static
/// method per expression, so you can open the code and set breakpoints in it.</item>
/// <item>The assembly is emitted with a portable PDB (sources embedded) and loaded into a collectible
/// <see cref="AssemblyLoadContext"/>, so debuggers can step into expressions and reloads free old code.</item>
/// <item>If the generated sources haven't changed since the last build, the existing assembly is reused.</item>
/// </list>
/// </summary>
public sealed class ExpressionCompiler
{
    private static readonly string[] Usings =
    {
        "System", "System.Collections.Generic", "System.Linq", "System.Net", "System.Security.Cryptography", "System.Text",
        "System.Text.RegularExpressions", "System.Xml", "System.Xml.Linq", "Newtonsoft.Json", "Newtonsoft.Json.Linq",
        "ApimLocal.Context", "ApimLocal.Expressions",
    };

    /// <summary>Every assembly the app can load, so expressions can use anything APIM allows and more.</summary>
    private static readonly Lazy<IReadOnlyList<MetadataReference>> References = new(() =>
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in ((string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))?.Split(Path.PathSeparator) ?? Array.Empty<string>())
            paths.Add(p);
        foreach (var a in new[] { typeof(GatewayContext).Assembly, typeof(JObject).Assembly })
            if (!string.IsNullOrEmpty(a.Location)) paths.Add(a.Location);

        var references = new List<MetadataReference>();
        foreach (var path in paths.Where(File.Exists))
        {
            try { references.Add(MetadataReference.CreateFromFile(path)); }
            catch (BadImageFormatException) { }
        }
        return references;
    });

    private readonly GatewayOptions _options;
    private readonly ILogger<ExpressionCompiler> _logger;
    private readonly object _lock = new();
    private ExpressionAssembly? _last;
    private int _generation;
    private bool _cleanedBin;

    /// <summary>Distinguishes this process's assembly files from a previous run's, which Windows may still have locked.</summary>
    private static readonly string RunId = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);

    public ExpressionCompiler(IOptions<GatewayOptions> options, ILogger<ExpressionCompiler> logger)
    {
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Folder for generated sources: Gateway:GeneratedPath, or .apim-local/generated next to the artifacts folder.</summary>
    public string GeneratedRoot => Path.GetFullPath(!string.IsNullOrEmpty(_options.GeneratedPath)
        ? _options.GeneratedPath
        : Path.Combine(Path.GetDirectoryName(Path.GetFullPath(_options.ConfigPath)) ?? ".", ".apim-local", "generated"));

    /// <summary>Creates an unbound expression. <see cref="Build"/> compiles it and binds its delegate.</summary>
    public CompiledExpression Register(string code, string location, bool isBlock) => new(code, location, isBlock);

    /// <summary>True when Gateway:ExpressionSourceMapping is <c>policy</c>: sequence points map to the policy XML files.</summary>
    public bool MapToPolicy => string.Equals(_options.ExpressionSourceMapping, "policy", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Generates, compiles, and loads the expressions, then binds each one to its compiled method.
    /// When <paramref name="emit"/> is false (other configuration errors exist), only compile errors are reported.
    /// </summary>
    public ExpressionBuildResult Build(IReadOnlyList<CompiledExpression> expressions, bool emit)
    {
        lock (_lock)
        {
            var root = GeneratedRoot;
            var files = Generate(expressions, root, Path.GetFullPath(_options.ConfigPath), MapToPolicy);
            var hash = Hash(files);

            if (emit && _last is { IsUnloaded: false } last && last.Hash == hash)
            {
                Bind(files, last.Assembly);
                return new ExpressionBuildResult(last, Array.Empty<ConfigDiagnostic>(), Reused: true);
            }

            WriteSources(files, root);

            var parseOptions = new CSharpParseOptions(LanguageVersion.Latest);
            var trees = files.Select(f => CSharpSyntaxTree.ParseText(SourceText.From(f.Text, Encoding.UTF8), parseOptions, f.FullPath)).ToList();
            var generation = Interlocked.Increment(ref _generation);
            var assemblyName = $"ApimLocal.Expressions.p{RunId}.g{generation}";
            var compilation = CSharpCompilation.Create(
                assemblyName,
                trees,
                References.Value,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                    optimizationLevel: _options.DebugExpressions ? OptimizationLevel.Debug : OptimizationLevel.Release,
                    nullableContextOptions: NullableContextOptions.Disable,
                    concurrentBuild: true));

            var errors = MapErrors(compilation.GetDiagnostics(), files, root);
            if (errors.Count > 0 || !emit) return new ExpressionBuildResult(null, errors, Reused: false);

            using var pe = new MemoryStream();
            using var pdb = new MemoryStream();
            var emitResult = compilation.Emit(pe, pdb,
                options: new EmitOptions(debugInformationFormat: DebugInformationFormat.PortablePdb),
                embeddedTexts: trees.Select(t => EmbeddedText.FromSource(t.FilePath, t.GetText())));
            if (!emitResult.Success)
                return new ExpressionBuildResult(null, MapErrors(emitResult.Diagnostics, files, root), Reused: false);

            var context = new AssemblyLoadContext($"apim-local-expressions-g{generation}", isCollectible: true);
            var (assembly, dllPath) = Load(context, root, assemblyName, pe, pdb);
            Bind(files, assembly);

            _last = new ExpressionAssembly(context, assembly, hash, generation, files.Sum(f => f.Methods.Count), root, dllPath, Describe(files));
            _logger.LogInformation("Compiled {Count} expression(s) into generation {Generation} ({Mode}). Sources: {Root}",
                _last.MethodCount, generation, _options.DebugExpressions ? "debug" : "release", root);
            return new ExpressionBuildResult(_last, Array.Empty<ConfigDiagnostic>(), Reused: false);
        }
    }

    // ------------------------------------------------------------------ Source generation

    private sealed record GeneratedMethod(string Name, IReadOnlyList<CompiledExpression> Handles, int FirstLine, int LastLine, int CodeStart, int? CodeLine);

    private sealed record GeneratedFile(string RelativePath, string FullPath, string ClassName, string Text, List<GeneratedMethod> Methods);

    /// <summary>
    /// One file per policy file, one method per distinct expression, ordered by line so unchanged files stay stable.
    /// When <paramref name="mapToPolicy"/> is set, each expression body is wrapped in <c>#line</c> directives that
    /// point at its lines in the policy file, so debuggers step through the policy XML instead of the .g.cs file.
    /// </summary>
    private static List<GeneratedFile> Generate(IReadOnlyList<CompiledExpression> expressions, string root, string policyRoot, bool mapToPolicy)
    {
        var files = new List<GeneratedFile>();
        var policyLines = new Dictionary<string, string[]?>(StringComparer.Ordinal);
        var classNames = new HashSet<string>(StringComparer.Ordinal);

        var byFile = expressions
            .GroupBy(e => (e.Location, e.Code, e.IsBlock))
            .Select(g => g.ToList())
            .GroupBy(g => g[0].SourceFile, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal);

        foreach (var fileGroup in byFile)
        {
            var relative = GeneratedPathFor(fileGroup.Key);
            var className = UniqueName(Identifier(Regex.Replace(relative, @"\.g\.cs$", string.Empty)), classNames);
            var sb = new StringBuilder();
            var line = 1;
            void Append(string text = "")
            {
                sb.Append(text).Append('\n');
                line++;
            }

            Append("// <auto-generated>");
            Append($"// Generated by apim-local from {fileGroup.Key}.");
            Append("// Edit the policy file, not this file. It's rewritten on every reload.");
            Append("// </auto-generated>");
            Append("#nullable disable");
            Append("#pragma warning disable CS0162, CS0168, CS0219, CS8321");
            foreach (var u in Usings) Append($"using {u};");
            Append();
            Append("namespace ApimLocal.Generated;");
            Append();
            Append($"internal static class {className}");
            Append("{");

            var methods = new List<GeneratedMethod>();
            var methodNames = new HashSet<string>(StringComparer.Ordinal);
            var ordered = fileGroup
                .OrderBy(g => g[0].SourceLine ?? int.MaxValue)
                .ThenBy(g => g[0].Location, StringComparer.Ordinal)
                .ThenBy(g => g[0].Code, StringComparer.Ordinal);

            foreach (var handles in ordered)
            {
                var e = handles[0];
                var baseName = e.SourceLine is { } l ? $"Line{l}_{Identifier(e.PolicyName, pascal: true)}" : $"Expr_{Identifier(e.PolicyName, pascal: true)}";
                var name = UniqueName(baseName, methodNames);

                if (methods.Count > 0) Append();
                Append($"    // {e.Location}");
                Append($"    public static object {name}(GatewayContext context)");
                var (prefix, code, suffix) = Body(e);
                var mapped = PolicyLocation(e, code, policyRoot, policyLines);
                // A debugger such as netcoredbg files a method under the document of its first sequence point, so
                // when mapping to the policy, hide the braces: every visible sequence point is then in the policy.
                var map = mapToPolicy && mapped is not null;
                if (map)
                {
                    (prefix, code, suffix) = Body(e, statementOnFirstLine: true);
                    Append("#line hidden");
                }
                Append("    {");
                var first = line;
                foreach (var codeLine in prefix) Append(codeLine);
                if (map) Append($"#line {mapped!.Value.Line} \"{mapped.Value.Path}\"");
                var codeStart = line;
                foreach (var codeLine in code) Append(codeLine);
                foreach (var codeLine in suffix) Append(codeLine);
                if (map) Append("#line hidden");
                var last = line - 1;
                Append("    }");
                if (map) Append("#line default");
                methods.Add(new GeneratedMethod(name, handles, first, last, codeStart, mapped?.Line));
            }

            Append("}");
            files.Add(new GeneratedFile(relative, Path.Combine(root, relative), className, sb.ToString(), methods));
        }
        return files;
    }

    /// <summary>
    /// The method body: <c>return expr;</c> for <c>@(...)</c>, the statements for <c>@{...}</c>. Code holds the
    /// lines that come from the policy, one per policy line; prefix and suffix are lines the generator adds.
    /// </summary>
    /// <remarks>
    /// With <paramref name="statementOnFirstLine"/>, a multi-line <c>@(...)</c> starts its <c>return (</c> on the
    /// first code line, so the statement's sequence point maps to the policy line where the expression starts.
    /// </remarks>
    private static (string[] Prefix, string[] Code, string[] Suffix) Body(CompiledExpression e, bool statementOnFirstLine = false)
    {
        var lines = e.Code.Replace("\r\n", "\n").Split('\n').ToList();
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0])) lines.RemoveAt(0);
        while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[^1])) lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 0) lines.Add(string.Empty);

        // Remove the indentation the code had inside the XML, keeping its relative indentation.
        var indent = lines.Skip(1).Where(l => l.Trim().Length > 0).Select(l => l.Length - l.TrimStart().Length).DefaultIfEmpty(0).Min();
        var dedented = lines.Select((l, i) => i == 0 ? l.Trim() : (l.Length >= indent ? l[indent..] : l.TrimStart()).TrimEnd()).ToList();

        if (e.IsBlock) return (Array.Empty<string>(), dedented.Select(l => l.Length == 0 ? string.Empty : "        " + l).ToArray(), Array.Empty<string>());
        if (dedented.Count == 1) return (Array.Empty<string>(), new[] { $"        return {dedented[0]};" }, Array.Empty<string>());
        if (statementOnFirstLine)
            return (Array.Empty<string>(), dedented.Select((l, i) => i == 0 ? "        return (" + l : "            " + l).ToArray(), new[] { "        );" });
        return (new[] { "        return (" }, dedented.Select(l => "            " + l).ToArray(), new[] { "        );" });
    }

    /// <summary>
    /// The policy file and the line where the expression's first line of code is. The recorded line is the
    /// element's, so search forward from it: an attribute can sit on a later line of a multi-line element, and
    /// a <c>@{</c> block's code usually starts on the next line. Falls back to the element's line.
    /// </summary>
    private static (string Path, int Line)? PolicyLocation(CompiledExpression e, string[] code, string policyRoot, Dictionary<string, string[]?> cache)
    {
        if (e.SourceLine is not { } start) return null;
        var path = Path.IsPathRooted(e.SourceFile) ? e.SourceFile : Path.GetFullPath(Path.Combine(policyRoot, e.SourceFile));
        if (!cache.TryGetValue(path, out var lines))
        {
            try { lines = File.Exists(path) ? File.ReadAllLines(path) : null; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { lines = null; }
            cache[path] = lines;
        }
        if (lines is null) return null;

        var needle = code.Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0);
        if (needle is not null && code.Length == 1 && !e.IsBlock && needle.StartsWith("return ", StringComparison.Ordinal))
            needle = needle["return ".Length..^1].Trim();
        if (!string.IsNullOrEmpty(needle))
        {
            for (var i = start - 1; i < lines.Length && i < start + 200; i++)
            {
                if (i < 0) continue;
                if (lines[i].Contains(needle, StringComparison.Ordinal) || WebUtility.HtmlDecode(lines[i]).Contains(needle, StringComparison.Ordinal))
                    return (path, i + 1);
            }
        }
        return (path, start);
    }

    /// <summary>apis/shop/operations/get-order/policy.xml → apis/shop/operations/get-order.g.cs</summary>
    private static string GeneratedPathFor(string sourceFile)
    {
        var path = sourceFile.Replace('\\', '/');
        if (path.EndsWith("/policy.xml", StringComparison.OrdinalIgnoreCase)) path = path[..^"/policy.xml".Length];
        else if (path.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)) path = path[..^4];
        if (path.Length == 0) path = "policy";
        return path + ".g.cs";
    }

    private static string Identifier(string text, bool pascal = false)
    {
        var parts = Regex.Split(text, "[^A-Za-z0-9]+").Where(p => p.Length > 0);
        var id = pascal
            ? string.Concat(parts.Select(p => char.ToUpperInvariant(p[0]) + p[1..]))
            : string.Join("_", parts);
        if (id.Length == 0) id = "Expr";
        return char.IsDigit(id[0]) ? "_" + id : id;
    }

    private static string UniqueName(string name, HashSet<string> used)
    {
        var candidate = name;
        for (var i = 2; !used.Add(candidate); i++) candidate = $"{name}_{i}";
        return candidate;
    }

    private static string Hash(IEnumerable<GeneratedFile> files)
    {
        using var sha = SHA256.Create();
        foreach (var f in files)
        {
            var bytes = Encoding.UTF8.GetBytes(f.RelativePath + "\0" + f.Text + "\0");
            sha.TransformBlock(bytes, 0, bytes.Length, null, 0);
        }
        sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
        return Convert.ToHexString(sha.Hash!);
    }

    private void WriteSources(IEnumerable<GeneratedFile> files, string root)
    {
        try
        {
            Directory.CreateDirectory(root);
            var expected = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in files)
            {
                expected.Add(f.FullPath);
                Directory.CreateDirectory(Path.GetDirectoryName(f.FullPath)!);
                // Only rewrite changed files, so editors and debuggers don't see churn in files you didn't touch.
                if (!File.Exists(f.FullPath) || File.ReadAllText(f.FullPath) != f.Text) File.WriteAllText(f.FullPath, f.Text, new UTF8Encoding(false));
            }

            foreach (var stale in Directory.GetFiles(root, "*.g.cs", SearchOption.AllDirectories).Where(p => !expected.Contains(p)))
                File.Delete(stale);
            foreach (var dir in Directory.GetDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Couldn't write generated expression sources to {Root}: {Message}. Set Gateway:GeneratedPath to a writable folder to debug expressions.", root, ex.Message);
        }
    }

    /// <summary>
    /// Loads the assembly from a DLL and PDB written under <c>bin/</c> in the generated folder. Debuggers find
    /// symbols next to a file-backed module reliably, while symbols passed in memory aren't supported by all
    /// of them (netcoredbg, for example). Falls back to loading from memory if the folder isn't writable.
    /// </summary>
    private (Assembly Assembly, string? Path) Load(AssemblyLoadContext context, string root, string assemblyName, MemoryStream pe, MemoryStream pdb)
    {
        var bin = Path.Combine(root, "bin");
        try
        {
            Directory.CreateDirectory(bin);
            if (!_cleanedBin)
            {
                // Remove files from earlier runs. Files still locked by another process are skipped.
                _cleanedBin = true;
                DeleteAssemblyFiles(Directory.GetFiles(bin, "ApimLocal.Expressions.*").Where(f => !Path.GetFileName(f).Contains($".p{RunId}.", StringComparison.Ordinal)));
            }

            var dllPath = Path.Combine(bin, assemblyName + ".dll");
            File.WriteAllBytes(dllPath, pe.ToArray());
            File.WriteAllBytes(Path.ChangeExtension(dllPath, ".pdb"), pdb.ToArray());
            return (context.LoadFromAssemblyPath(dllPath), dllPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("Couldn't write expression assemblies to {Bin}: {Message}. Loading from memory; some debuggers won't find symbols.", bin, ex.Message);
            pe.Position = 0;
            pdb.Position = 0;
            return (context.LoadFromStream(pe, pdb), null);
        }
    }

    internal static void DeleteAssemblyFiles(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    /// <summary>Where each compiled expression comes from and where its generated method is, for <c>/_local/api/expressions</c>.</summary>
    private static IReadOnlyList<ExpressionInfo> Describe(IEnumerable<GeneratedFile> files)
        => files.SelectMany(f => f.Methods.Select(m =>
        {
            var e = m.Handles[0];
            var parts = e.Location.Split(" > ");
            return new ExpressionInfo(
                e.Location, e.SourceFile, e.SourceLine, m.CodeLine,
                parts.Length >= 3 ? parts[1] : null, e.PolicyName,
                f.FullPath, m.CodeStart, $"ApimLocal.Generated.{f.ClassName}.{m.Name}", e.IsBlock);
        })).ToList();

    private static void Bind(IEnumerable<GeneratedFile> files, Assembly assembly)
    {
        foreach (var file in files)
        {
            var type = assembly.GetType("ApimLocal.Generated." + file.ClassName, throwOnError: true)!;
            foreach (var method in file.Methods)
            {
                var invoker = type.GetMethod(method.Name, BindingFlags.Public | BindingFlags.Static)!.CreateDelegate<Func<GatewayContext, object>>();
                foreach (var handle in method.Handles) handle.Bind(invoker, $"{file.RelativePath}:{method.FirstLine}");
            }
        }
    }

    /// <summary>Reports compile errors against the policy file and line, with the generated location for reference.</summary>
    private static List<ConfigDiagnostic> MapErrors(IEnumerable<Diagnostic> diagnostics, IReadOnlyList<GeneratedFile> files, string root)
    {
        var errors = new List<ConfigDiagnostic>();
        foreach (var group in diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).GroupBy(d =>
        {
            var span = d.Location.GetLineSpan();
            var file = files.FirstOrDefault(f => string.Equals(f.FullPath, span.Path, StringComparison.Ordinal));
            var line = span.StartLinePosition.Line + 1;
            return (File: file, Method: file?.Methods.FirstOrDefault(m => line >= m.FirstLine && line <= m.LastLine), Line: line);
        }).GroupBy(g => (g.Key.File, g.Key.Method)))
        {
            var (file, method) = group.Key;
            var messages = group.SelectMany(g => g.Select(d => d.GetMessage(CultureInfo.InvariantCulture))).Distinct().ToList();
            if (method is null)
            {
                var text = $"Generated expression code failed to compile: {string.Join(" ", messages)}";
                errors.Add(new ConfigDiagnostic { Code = "expression-compile", Message = text, Text = text });
                continue;
            }
            var e = method.Handles[0];
            var generatedLine = group.Min(g => g.Key.Line);
            var code = e.Code.ReplaceLineEndings(" ").Trim();
            errors.Add(new ConfigDiagnostic
            {
                Code = "expression-compile",
                File = e.SourceFile,
                Line = e.SourceLine,
                Message = string.Join(" ", messages),
                GeneratedFile = file!.FullPath,
                GeneratedLine = generatedLine,
                Text = $"{e.Location}: expression failed to compile:{Environment.NewLine}  {string.Join(Environment.NewLine + "  ", messages)}" +
                       $"{Environment.NewLine}  Code: {(code.Length > 200 ? code[..200] + "…" : code)}{Environment.NewLine}  Generated: {file.FullPath}:{generatedLine}",
            });
        }
        return errors;
    }
}

/// <summary>
/// One compiled expression: its policy file, the element's line and the line its code starts on, section and
/// policy, and the generated method that runs it (file, first line of code, and full method name).
/// </summary>
public sealed record ExpressionInfo(
    string Location, string SourceFile, int? SourceLine, int? CodeLine, string? Section, string Policy,
    string GeneratedFile, int GeneratedLine, string Method, bool IsBlock);

public sealed record ExpressionBuildResult(ExpressionAssembly? Assembly, IReadOnlyList<ConfigDiagnostic> Diagnostics, bool Reused)
{
    public IReadOnlyList<string> Errors => Diagnostics.Select(d => d.Text).ToList();
}

/// <summary>One compiled generation of expressions, loaded in its own collectible load context.</summary>
public sealed class ExpressionAssembly
{
    private readonly AssemblyLoadContext _context;

    internal ExpressionAssembly(AssemblyLoadContext context, Assembly assembly, string hash, int generation, int methodCount, string root, string? path,
        IReadOnlyList<ExpressionInfo> expressions)
    {
        Expressions = expressions;
        _context = context;
        Path = path;
        Assembly = assembly;
        Hash = hash;
        Generation = generation;
        MethodCount = methodCount;
        Root = root;
    }

    public Assembly Assembly { get; }
    public string Hash { get; }
    public int Generation { get; }
    public int MethodCount { get; }

    /// <summary>Every compiled expression in this generation, with its policy and generated locations.</summary>
    public IReadOnlyList<ExpressionInfo> Expressions { get; }
    public string Root { get; }

    /// <summary>The DLL on disk, with its PDB next to it, or null when loaded from memory.</summary>
    public string? Path { get; }

    public bool IsUnloaded { get; private set; }

    /// <summary>Starts unloading. Requests still running this code finish first; the runtime frees it once nothing references it.</summary>
    public void Unload()
    {
        if (IsUnloaded) return;
        IsUnloaded = true;
        _context.Unload();
    }

    /// <summary>Deletes the DLL and PDB. Call after the runtime has released them; locked files are left for the next run's cleanup.</summary>
    public void DeleteFiles()
    {
        if (Path is null) return;
        ExpressionCompiler.DeleteAssemblyFiles(new[] { Path, System.IO.Path.ChangeExtension(Path, ".pdb") });
    }
}

/// <summary>A policy expression. Bound to a compiled method after <see cref="ExpressionCompiler.Build"/>.</summary>
public sealed class CompiledExpression
{
    private Func<GatewayContext, object>? _invoker;

    internal CompiledExpression(string code, string location, bool isBlock)
    {
        Code = code;
        Location = location;
        IsBlock = isBlock;

        // Location is "<file>[:line] > <section> > <policy>".
        var parts = location.Split(" > ");
        var source = parts[0];
        var m = Regex.Match(source, @"^(.*):(\d+)$");
        SourceFile = m.Success ? m.Groups[1].Value : source;
        SourceLine = m.Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : null;
        PolicyName = parts.Length > 0 ? parts[^1] : "expression";
    }

    public string Code { get; }
    public string Location { get; }
    public bool IsBlock { get; }
    public string SourceFile { get; }
    public int? SourceLine { get; }
    public string PolicyName { get; }

    /// <summary>The generated file and line of the method, relative to the generated folder.</summary>
    public string? GeneratedLocation { get; private set; }

    internal void Bind(Func<GatewayContext, object> invoker, string generatedLocation)
    {
        _invoker = invoker;
        GeneratedLocation = generatedLocation;
    }

    public Task<object?> EvaluateAsync(GatewayContext context)
    {
        var invoker = _invoker ?? throw new InvalidOperationException($"Expression at {Location} wasn't compiled.");
        try
        {
            return Task.FromResult<object?>(invoker(context));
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
        var isBlock = false;
        if (trimmed.StartsWith("@(", StringComparison.Ordinal) && trimmed.EndsWith(')')) code = trimmed[2..^1];
        else if (trimmed.StartsWith("@{", StringComparison.Ordinal) && trimmed.EndsWith('}'))
        {
            code = trimmed[2..^1];
            isBlock = true;
        }

        if (code is null) return new PolicyValue(raw, null);

        var expression = compiler.Register(code, location, isBlock);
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
