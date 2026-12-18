namespace SparkyEdit.Dev;

using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.VideoAndImageDecoding;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;

/// <summary>
/// <c>SparkyEdit --validate-custom clip.spcustom [--manifest-only]</c> checks a custom clip against the contract
/// (docs/ai/subsystems/custom-clip-contract.md): the manifest, then (unless <c>--manifest-only</c>) the worker itself,
/// by rendering two real frames. No window or GPU needed. Exit code 0 = conforms, 1 = does not.
/// </summary>
public static class CustomClipValidator
{
    public const string Flag = "--validate-custom";

    private const int ValidatorOwnerId = -4242;

    public static int Run(string[] args)
    {
        int at = Array.IndexOf(args, Flag);
        string? path = at >= 0 && at + 1 < args.Length && !args[at + 1].StartsWith("--", StringComparison.Ordinal) ? args[at + 1] : null;
        bool manifestOnly = args.Contains("--manifest-only");
        if (path == null)
        {
            Console.WriteLine("usage: SparkyEdit --validate-custom <clip.spcustom> [--manifest-only]");
            return 2;
        }

        CustomManifest m;
        try
        {
            m = CustomManifest.Load(path);
        }
        catch (Exception ex)
        {
            Console.WriteLine("manifest: REJECTED");
            Console.WriteLine(ex.Message);
            return 1;
        }

        Console.WriteLine($"manifest: '{m.Name}' ({m.Id})  contract {(m.Contract == 0 ? "legacy" : m.Contract.ToString())}  {m.Width}x{m.Height} @ {m.Fps:0.##} fps  {(m.Stateful ? "stateful" : "stateless")}  {m.Params.Count} params");
        Console.WriteLine($"  inputs : {Describe(m.Inputs)}");
        Console.WriteLine($"  outputs: {Describe(m.Outputs)}");
        foreach (ContractDiagnostic d in m.Diagnostics)
            Console.WriteLine("  " + d);

        int warnings = m.Diagnostics.Count(d => d.Severity == ContractSeverity.Warning);
        if (manifestOnly)
        {
            Console.WriteLine(warnings == 0 ? "result: manifest conforms" : $"result: manifest loads with {warnings} warning(s)");
            return 0;
        }

        bool ok = true;
        try
        {
            var host = CustomClipHost.Instance;
            var sw = Stopwatch.StartNew();
            CustomFrameResult f0 = host.RenderFrame(ValidatorOwnerId, m, 0, 0.0, m.Fps, m.Width, m.Height, m.DefaultParams(), TimeSpan.FromSeconds(30));
            long firstMs = sw.ElapsedMilliseconds;
            if (f0.Bgra == null)
            {
                Console.WriteLine($"worker  : FAILED on frame 0: {f0.Error}");
                return 1;
            }

            sw.Restart();
            CustomFrameResult f1 = host.RenderFrame(ValidatorOwnerId, m, 1, 1.0 / m.Fps, m.Fps, m.Width, m.Height, m.DefaultParams(), TimeSpan.FromSeconds(30));
            long nextMs = sw.ElapsedMilliseconds;
            if (f1.Bgra == null)
            {
                Console.WriteLine($"worker  : FAILED on frame 1: {f1.Error}");
                return 1;
            }

            Console.WriteLine($"worker  : frame 0 in {firstMs} ms (includes start-up), frame 1 in {nextMs} ms, returned {f0.Width}x{f0.Height}{(f0.HasAlpha ? " with alpha" : "")}");
            if (f0.Width != m.Width || f0.Height != m.Height)
            {
                Console.WriteLine($"  WARNING worker.size: asked for {m.Width}x{m.Height} but the worker returned {f0.Width}x{f0.Height}.");
                warnings++;
            }
            if (IsUniform(f0.Bgra))
            {
                Console.WriteLine("  WARNING worker.blank: frame 0 is a single flat color; the worker may not be drawing anything.");
                warnings++;
            }

            // A world that declared real 3D content ("geometry"): ask for frames a little apart (a world that animates changes shape) and say what the editor actually read.
            if (m.ProvidesWorld)
            {
                int mid = Math.Max(2, (int)Math.Round(m.Fps * Math.Min(m.Duration * 0.4, 2.0)));
                foreach (int frame in new[] { 0, mid })
                {
                    CustomFrameResult wf = host.RenderFrame(ValidatorOwnerId, m, frame, frame / (double)m.Fps, m.Fps, m.Width, m.Height, m.DefaultParams(), TimeSpan.FromSeconds(30));
                    if (wf.Bgra == null)
                    {
                        Console.WriteLine($"world   : FAILED on frame {frame}: {wf.Error}");
                        ok = false;
                        continue;
                    }

                    CustomWorldFrame? world = wf.World;
                    if (world == null || world.IsEmpty)
                    {
                        Console.WriteLine($"world   : frame {frame}: the worker declared geometry but the editor read no mesh or light from it.");
                        Console.WriteLine("  ERROR world.empty: nothing arrived (does the worker answer when the request says \"world\": true, and set header flag bit 2?)");
                        ok = false;
                        continue;
                    }

                    long vertices = world.Meshes.Sum(p => (long)p.VertexCount), triangles = world.Meshes.Sum(p => (long)p.Indices.Length / 3);
                    Console.WriteLine($"world   : frame {frame}: {world.Meshes.Count} mesh part(s), {vertices:N0} vertices, {triangles:N0} triangles, {world.Lights.Count} light(s)"
                        + (world.UnknownBlocks.Count > 0 ? $", skipped unknown block(s): {string.Join(", ", world.UnknownBlocks)}" : ""));
                    if (world.Problem != null)
                    {
                        Console.WriteLine($"  ERROR world.problem: {world.Problem}");
                        ok = false;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine("worker  : FAILED: " + ex.Message);
            ok = false;
        }
        finally
        {
            CustomClipHost.Instance.Invalidate(m.ManifestPath);
        }

        Console.WriteLine(ok ? (warnings == 0 ? "result: conforms" : $"result: conforms with {warnings} warning(s)") : "result: does NOT conform");
        return ok ? 0 : 1;
    }

    private static string Describe(System.Collections.Generic.IReadOnlyDictionary<string, CapabilityLevel> caps) =>
        caps.Count == 0 ? "(none declared)" : string.Join(", ", caps.Select(kv => $"{kv.Key}={kv.Value.ToString().ToLowerInvariant()}"));

    private static bool IsUniform(byte[] bgra)
    {
        if (bgra.Length < 8)
            return false;
        for (int i = 4; i < bgra.Length; i += 4)
        {
            if (bgra[i] != bgra[0] || bgra[i + 1] != bgra[1] || bgra[i + 2] != bgra[2] || bgra[i + 3] != bgra[3])
                return false;
        }
        return true;
    }
}
