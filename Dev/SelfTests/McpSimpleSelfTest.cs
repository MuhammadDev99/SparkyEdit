namespace SparkyEdit.Dev.SelfTests;

using Newtonsoft.Json.Linq;
using SparkyEdit.Mcp;
using SparkyEdit.Mcp.Creator;
using SparkyEdit.Mcp.Simple;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// <c>SparkyEdit --mcp-simple-test</c> verifies the Fearless 10 MCP mode, declarative <c>place</c> translation,
/// 1:1 frame cropping, beat-tick strip overlay, and animated HTML sandbox security/hash without a GUI or GPU.
/// </summary>
public static class McpSimpleSelfTest
{
    public const string Flag = "--mcp-simple-test";

    private static int _failures;

    public static int Run(string[] args)
    {
        TestModeParsingAndToolList();
        TestPlaceExecutor();
        TestCropAndBeatStrip();
        TestHtmlAnimatorHelpers();
        TestShadertoyAndAudioDsp();

        if (Array.IndexOf(args, "--live") >= 0)
            TestLiveFluidAndDspAsync().GetAwaiter().GetResult();

        Console.WriteLine(_failures == 0 ? "mcp-simple-test: all passed" : $"mcp-simple-test: {_failures} FAILED");
        return _failures == 0 ? 0 : 1;
    }

    private static void Check(string what, bool ok)
    {
        if (!ok)
            _failures++;
        Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
    }

    private static void TestModeParsingAndToolList()
    {
        McpOptions def = McpOptions.Parse([]);
        Check("options: default mode is Simple", def.Mode == McpMode.Simple);

        McpOptions full = McpOptions.Parse(["--mcp-mode=full"]);
        Check("options: --mcp-mode=full switches to Full", full.Mode == McpMode.Full);

        var simpleTools = new McpTools(def);
        JArray simpleList = simpleTools.ListJson();
        string[] expected = ["state", "import", "place", "create_visual", "create_audio", "cut_ranges", "speech_edit", "preview", "listen", "script", "roto", "track", "undo", "export"];
        string[] actual = simpleList.Select(t => (string)t["name"]!).ToArray();
        Check($"simple: exposes expected {expected.Length} tools", actual.Length == expected.Length && expected.SequenceEqual(actual));
        Check("import: resolves relative path against projectDir",
            SimpleMcpTools.ResolveProjectPath("media/fluid.mp4", "/tmp/demo/demo.sparky") == System.IO.Path.GetFullPath("/tmp/demo/media/fluid.mp4"));

        var fullTools = new McpTools(full);
        Check("full: exposes all legacy tools (>=45)", fullTools.ListJson().Count >= 45);
    }

    private static void TestPlaceExecutor()
    {
        (double cx, double cy) = PlaceExecutor.PixelToSparkyPosition(0, 0, 1920, 1080);
        Check("place: center (0,0) maps to (0,0)", Math.Abs(cx) < 1e-6 && Math.Abs(cy) < 1e-6);

        (double tlx, double tly) = PlaceExecutor.PixelToSparkyPosition(960, 540, 1920, 1080, origin: "top-left");
        Check("place: top-left (960,540) at 1080p maps to center (0,0)", Math.Abs(tlx) < 1e-6 && Math.Abs(tly) < 1e-6);

        Check("place: ease-out -> outCubic", PlaceExecutor.MapCssEasing("ease-out") == "outCubic");
        Check("place: spring -> outBack:2.2", PlaceExecutor.MapCssEasing("spring(1, 100, 10)") == "outBack:2.2");
        Check("place: cubic-bezier overshoot -> outBack", PlaceExecutor.MapCssEasing("cubic-bezier(0.34, 1.56, 0.64, 1)") == "outBack");

        var close = PlaceExecutor.SuggestClosest("Additve", ["Normal", "Add", "Screen", "Multiply"]);
        Check("place: SuggestClosest ranks Add first for Additve", close.Count > 0 && close[0] == "Add");

        var ops = JArray.Parse("""
        [
          { "op": "text", "ref": "title", "text": "HELLO \"WORLD\"", "track": 2, "start": 1.0, "duration": 3.0 },
          { "op": "animate", "target_ref": "title", "param": "scale", "t0": 1.0, "t1": 1.5, "from": 80, "to": 100, "ease": "ease-out" }
        ]
        """);
        (string? script, string? err) = PlaceExecutor.BuildScript(ops, 1920, 1080);
        Check("place: BuildScript succeeds and converts timeline time to clip-local",
            err == null && script != null && script.Contains("Math.Max(0, 1 - _c1_start)", StringComparison.Ordinal) && script.Contains("outCubic", StringComparison.Ordinal));
    }

    private static void TestCropAndBeatStrip()
    {
        int w = 40, h = 20;
        var bgra = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = (y * w + x) * 4;
                bgra[i] = 10; bgra[i + 1] = 20; bgra[i + 2] = (byte)x; bgra[i + 3] = 255;
            }
        byte[] cropped = FrameCapture.CropBgraToRgb(bgra, w, h, new CropRect(5, 4, 12, 8), 1280, out int cw, out int ch);
        Check("crop: 1:1 crop returns exact 12x8 pixels", cw == 12 && ch == 8 && cropped.Length == 12 * 8 * 3 && cropped[0] == 5);

        var cells = new List<StripCell>
        {
            new(Enumerable.Repeat((byte)100, 160 * 90 * 3).ToArray(), 160, 90, "0s f0"),
            new(Enumerable.Repeat((byte)120, 160 * 90 * 3).ToArray(), 160, 90, "1s f24"),
        };
        var overlay = new BeatOverlay(0, 2, [0.5, 1.0, 1.5], [0.2, 0.8, 0.4, 0.9]);
        byte[] strip = StripComposer.Compose(cells, 2, out int sw, out int sh, overlay);
        StripComposer.SizeOf(160, 90, 2, 2);
        (_, int baseH) = StripComposer.SizeOf(160, 90, 2, 2);
        Check("strip: beat overlay adds bottom bar", sh > baseH && strip.Length == sw * sh * 3);
    }

    private static void TestHtmlAnimatorHelpers()
    {
        string csp = HtmlAnimator.BuildCsp();
        Check("html-animator: CSP blocks network and frames while allowing inline script",
            csp.Contains("connect-src 'none'", StringComparison.Ordinal) &&
            csp.Contains("frame-src 'none'", StringComparison.Ordinal) &&
            csp.Contains("script-src 'unsafe-inline'", StringComparison.Ordinal));

        var o1 = new AnimatedHtmlOptions { Html = "<canvas></canvas>", Width = 1280, Height = 720, Fps = 24, Duration = 2.0 };
        var o2 = new AnimatedHtmlOptions { Html = "<canvas></canvas>", Width = 1280, Height = 720, Fps = 24, Duration = 2.0 };
        Check("html-animator: content hash is deterministic", HtmlAnimator.ComputeHash(o1) == HtmlAnimator.ComputeHash(o2));
    }

    private static void TestShadertoyAndAudioDsp()
    {
        McpOptions noCode = McpOptions.Parse([]);
        McpOptions withCode = McpOptions.Parse(["--mcp-allow-code"]);
        Check("options: AllowCode defaults to false and enables with --mcp-allow-code", !noCode.AllowCode && withCode.AllowCode);

        string glsl = "void mainImage(out vec4 fragColor, in vec2 fragCoord) { vec2 uv = fragCoord / iResolution.xy; fragColor = vec4(mix(vec3(1.0), vec3(0.0), fract(uv.x)), 1.0); }";
        string hlslOut = ShadertoyAdapter.Translate(glsl);
        Check("shadertoy: translates GLSL void mainImage to Effect(EffectInput e)",
            hlslOut.Contains("float4 Effect(EffectInput e)", StringComparison.Ordinal) &&
            hlslOut.Contains("float2 uv", StringComparison.Ordinal) &&
            hlslOut.Contains("lerp(", StringComparison.Ordinal) &&
            hlslOut.Contains("frac(", StringComparison.Ordinal));

        string native = "float4 Effect(EffectInput e) { return e.color; }";
        Check("shadertoy: leaves native Effect(EffectInput e) untouched", ShadertoyAdapter.Translate(native) == native);

        var d1 = new AudioDspOptions { Code = "function sample(t){ return Math.sin(t*440*6.283); }", Duration = 1.0, SampleRate = 48000 };
        var d2 = new AudioDspOptions { Code = "function sample(t){ return Math.sin(t*440*6.283); }", Duration = 1.0, SampleRate = 48000 };
        Check("audio-dsp: content hash is deterministic", AudioDspRunner.ComputeHash(d1) == AudioDspRunner.ComputeHash(d2));

        string wavTmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "sparky-dsp-test-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            AudioDspRunner.WriteWav16Stereo(wavTmp, [0.5f, float.NaN, -1.5f], [-0.5f, float.PositiveInfinity, 1.5f], 48000);
            byte[] bytes = System.IO.File.ReadAllBytes(wavTmp);
            Check("audio-dsp: WriteWav16Stereo writes valid 44-byte RIFF/WAVE header + 3 stereo samples",
                bytes.Length == 44 + 3 * 4 && bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F');
        }
        finally
        {
            try { System.IO.File.Delete(wavTmp); } catch { }
        }

        var c1 = new CodeClipOptions { Language = "python", Code = "print(1)", Width = 1280, Height = 720, Fps = 24, Duration = 2.0 };
        var c2 = new CodeClipOptions { Language = "python", Code = "print(1)", Width = 1280, Height = 720, Fps = 24, Duration = 2.0 };
        Check("code-clip: content hash is deterministic", CodeClipRunner.ComputeHash(c1) == CodeClipRunner.ComputeHash(c2));

        var track = new AudioReactiveTrack(0.0, 2.0, 120.0, [0.0, 0.5, 1.0, 1.5], [0.2, 0.8, 0.4]);
        AudioReactiveSample sBeat = track.SampleAt(0.5);
        AudioReactiveSample sMid = track.SampleAt(0.75);
        Check("audio-reactive: detects beat at 0.5s and mid-beat phase ~0.5 at 0.75s",
            sBeat.IsBeat && !sMid.IsBeat && Math.Abs(sMid.BeatPhase - 0.5) < 0.05 && sBeat.Energy > 0.3);

        var baseOpt = new AnimatedHtmlOptions { Html = "<canvas></canvas>", Width = 320, Height = 180, Fps = 12, Duration = 1.0 };
        var audioOpt = baseOpt with { Audio = track };
        Check("html-animator: hash changes when AudioReactiveTrack is attached",
            HtmlAnimator.ComputeHash(baseOpt) != HtmlAnimator.ComputeHash(audioOpt));
    }

    private static async System.Threading.Tasks.Task TestLiveFluidAndDspAsync()
    {
        string fluidHtml = """
        <canvas id="c" width="320" height="180"></canvas>
        <script>
        const ctx = document.getElementById('c').getContext('2d');
        window.renderFrame = ({ t, width, height, audio }) => {
          ctx.clearRect(0, 0, width, height);
          const pulse = 1 + (audio?.energy || 0) * 0.6 + (audio?.isBeat ? 0.35 : 0);
          for (let i = 0; i < 18; i++) {
            const a = t * 3.0 + i * 0.35;
            const x = width * 0.5 + Math.cos(a) * (35 + i * 3) * pulse;
            const y = height * 0.5 + Math.sin(a * 1.4) * (25 + i * 2) * pulse;
            const g = ctx.createRadialGradient(x, y, 2, x, y, 28);
            g.addColorStop(0, `hsla(${(i * 20 + t * 180) % 360}, 100%, 65%, 0.85)`);
            g.addColorStop(1, 'rgba(0,0,0,0)');
            ctx.fillStyle = g;
            ctx.beginPath();
            ctx.arc(x, y, 28, 0, Math.PI * 2);
            ctx.fill();
          }
        };
        </script>
        """;

        var synthAudio = new AudioReactiveTrack(0.0, 1.0, 120.0, [0.0, 0.5, 1.0], [0.9, 0.4, 0.95]);
        var opts = new AnimatedHtmlOptions { Html = fluidHtml, Width = 320, Height = 180, Fps = 12, Duration = 1.0, Transparent = true, Name = "FluidTest", Audio = synthAudio };
        (byte[] stripPng, List<string> warnings) = await HtmlAnimator.PreviewStripAsync(opts, 4, System.Threading.CancellationToken.None);
        bool pngOk = stripPng.Length > 10_000 && stripPng[0] == 0x89 && stripPng[1] == (byte)'P' && stripPng[2] == (byte)'N' && stripPng[3] == (byte)'G';
        Check("live-fluid: HtmlAnimator.PreviewStripAsync renders valid PNG strip", pngOk);
        if (pngOk)
            await System.IO.File.WriteAllBytesAsync("/tmp/sparky_fluid_preview.png", stripPng);

        AnimatedWebVideo v1 = await HtmlAnimator.RenderVideoAsync(opts, System.Threading.CancellationToken.None);
        AnimatedWebVideo v2 = await HtmlAnimator.RenderVideoAsync(opts, System.Threading.CancellationToken.None);
        Check("live-fluid: RenderVideoAsync produces WebM + hits cache on 2nd call",
            System.IO.File.Exists(v1.Path) && new System.IO.FileInfo(v1.Path).Length > 1024 && v2.CacheHit);

        string dspCode = "function sample(t) { const f = 140 * Math.exp(-t * 3.5) + 45; return Math.sin(2 * Math.PI * f * t) * Math.exp(-t * 2.5) * 0.7; }";
        var dspOpts = new AudioDspOptions { Code = dspCode, Duration = 0.8, SampleRate = 48000, Name = "SubDropTest" };
        AudioDspResult a1 = await AudioDspRunner.RenderWavAsync(dspOpts, System.Threading.CancellationToken.None);
        AudioDspResult a2 = await AudioDspRunner.RenderWavAsync(dspOpts, System.Threading.CancellationToken.None);
        Check("live-dsp: RenderWavAsync produces 48kHz WAV + hits cache on 2nd call",
            System.IO.File.Exists(a1.Path) && new System.IO.FileInfo(a1.Path).Length > 44 && a2.CacheHit);
        _ = warnings;
    }
}
