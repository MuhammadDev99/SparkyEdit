namespace SparkyEdit.SceneTransitions;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>Globals object passed into Stage 11 C# scene transition templates.</summary>
public sealed class SceneTemplateGlobals
{
    public required SceneTransitionContext ctx { get; init; }
}

/// <summary>Result of compiling and baking a Stage 11 scene transition template.</summary>
public sealed record SceneBakeResult(bool Success, BakedSceneTransition? Baked, string? Error);

/// <summary>
/// Compiles and runs Stage 11 C# scene transition templates in a strict sandbox limited to <see cref="SceneTransitionContext"/>, <see cref="Mesh"/>, <see cref="SceneEase"/>, and <see cref="System.Numerics"/>.
/// Templates are compiled once and cached by SHA-256 hash of their source text, so parameter edits and duration trims re-bake in a few milliseconds.
/// Runtime kill switch: <c>SPARKYEDIT_FX_SCENE=off</c> disables all scene transitions (they fall back to Cross Dissolve).
/// </summary>
public static class SceneTransitionCompiler
{
    private static readonly TimeSpan BakeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>Kill switch <c>SPARKYEDIT_FX_SCENE=off</c> (default: on).</summary>
    public static bool Enabled { get; } = ReadEnabled();

    private static bool ReadEnabled()
    {
        string? v = Environment.GetEnvironmentVariable("SPARKYEDIT_FX_SCENE");
        if (string.IsNullOrWhiteSpace(v))
            return true;
        return !(v.Equals("off", StringComparison.OrdinalIgnoreCase) || v == "0" || v.Equals("false", StringComparison.OrdinalIgnoreCase));
    }

    private static readonly ScriptOptions SandboxOptions = ScriptOptions.Default
        .WithReferences(
            typeof(object).Assembly,
            typeof(Enumerable).Assembly,
            typeof(List<>).Assembly,
            typeof(Vector3).Assembly,
            Assembly.Load("System.Runtime"),
            typeof(SceneTransitionContext).Assembly)
        .WithImports(
            "System",
            "System.Linq",
            "System.Collections.Generic",
            "System.Numerics",
            "SparkyEdit.SceneTransitions")
        .WithOptimizationLevel(OptimizationLevel.Release);

    // Forbidden tokens / namespaces so a template can never access files, network, processes, reflection, environment, or host editor APIs.
    private static readonly Regex ForbiddenPattern = new(
        @"\b(System\.IO|System\.Net|System\.Diagnostics|System\.Reflection|System\.Runtime\.InteropServices|System\.Environment|System\.Threading|System\.Security|SparkyEdit\.TimelinePanel|SparkyEdit\.Features|SparkyEdit\.ScriptPanel|SparkyEdit\.Mcp|File|Directory|FileInfo|DirectoryInfo|Path|Process|HttpClient|WebClient|Socket|Assembly|DllImport|Marshal|Unsafe|GC|AppDomain|Environment)\b",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex StripComments = new(@"//[^\r\n]*|/\*[\s\S]*?\*/", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private sealed record CachedScript(ScriptRunner<object>? Runner, string? CompileError);

    private static readonly ConcurrentDictionary<string, CachedScript> Cache = new(StringComparer.Ordinal);

    /// <summary>Validates and compiles a template without executing it (used by MCP <c>create_transition</c> to report compile errors immediately).</summary>
    public static string? Validate(string templateSource)
    {
        if (string.IsNullOrWhiteSpace(templateSource))
            return "Scene transition template source is empty.";
        CachedScript compiled = GetOrCompile(templateSource);
        return compiled.CompileError;
    }

    /// <summary>Compiles (cached) and executes a scene transition template to produce a deterministic <see cref="BakedSceneTransition"/>.</summary>
    public static SceneBakeResult Bake(
        string templateId,
        string templateSource,
        float durationSeconds,
        float canvasAspect,
        int seed,
        float[] parameters)
    {
        if (!Enabled)
            return new SceneBakeResult(false, null, "SPARKYEDIT_FX_SCENE=off");
        if (string.IsNullOrWhiteSpace(templateSource))
            return new SceneBakeResult(false, null, "Scene transition template source is empty.");

        CachedScript compiled = GetOrCompile(templateSource);
        if (compiled.CompileError != null || compiled.Runner == null)
            return new SceneBakeResult(false, null, compiled.CompileError ?? "Template failed to compile.");

        var ctx = new SceneTransitionContext(templateId, durationSeconds, canvasAspect, seed, parameters);
        var globals = new SceneTemplateGlobals { ctx = ctx };

        try
        {
            using var cts = new CancellationTokenSource(BakeTimeout);
            Task<object> task = compiled.Runner(globals, cts.Token);
            if (!task.Wait(BakeTimeout))
                return new SceneBakeResult(false, null, $"Scene transition template '{templateId}' timed out after {BakeTimeout.TotalSeconds:0.#}s.");

            BakedSceneTransition baked = ctx.Build();
            if (baked.Objects.Count == 0)
                return new SceneBakeResult(false, null, $"Scene transition template '{templateId}' added no 3D objects.");
            return new SceneBakeResult(true, baked, null);
        }
        catch (AggregateException ag) when (ag.InnerException != null)
        {
            return new SceneBakeResult(false, null, $"Scene transition '{templateId}' runtime error: {ag.InnerException.Message}");
        }
        catch (Exception ex)
        {
            return new SceneBakeResult(false, null, $"Scene transition '{templateId}' runtime error: {ex.Message}");
        }
    }

    private static CachedScript GetOrCompile(string source)
    {
        string key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source)));
        return Cache.GetOrAdd(key, _ => CompileUncached(source));
    }

    private static CachedScript CompileUncached(string source)
    {
        // Sandbox check on comment-stripped source
        string stripped = StripComments.Replace(source, " ");
        Match forbidden = ForbiddenPattern.Match(stripped);
        if (forbidden.Success)
            return new CachedScript(null, $"Sandbox violation: '{forbidden.Value}' is not allowed in a scene transition template. Use only ctx, Mesh, SceneEase, and System.Numerics.");

        try
        {
            Script<object> script = CSharpScript.Create<object>(source, SandboxOptions, typeof(SceneTemplateGlobals));
            var diags = script.Compile();
            var errors = diags.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (errors.Count > 0)
            {
                string msg = string.Join("\n", errors.Take(5).Select(e =>
                {
                    FileLinePositionSpan span = e.Location.GetLineSpan();
                    int line = span.StartLinePosition.Line + 1;
                    return $"Line {line}: {e.GetMessage()}";
                }));
                return new CachedScript(null, msg);
            }
            return new CachedScript(script.CreateDelegate(), null);
        }
        catch (CompilationErrorException ex)
        {
            return new CachedScript(null, string.Join("\n", ex.Diagnostics.Take(5).Select(d => d.ToString())));
        }
        catch (Exception ex)
        {
            return new CachedScript(null, ex.Message);
        }
    }
}
