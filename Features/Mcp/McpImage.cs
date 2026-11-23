namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.Mcp.Creator;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using AssetPlacement = global::SparkyEdit.TimelinePanel.Features.AssetPlacement;
using TlTimeline = global::SparkyEdit.TimelinePanel.Core.Timeline;

/// <summary>
/// The 2D maker: <c>preview_image</c> draws a picture from a JSON description (see <see cref="ImageBuilder"/>) and sends it back, <c>create_image</c> also saves it as a PNG in
/// <c>Documents\SparkyEdit\MCP Images</c>, imports it into the asset panel and, when asked, puts it on the timeline in the same call (one undo step). The saved file can also be used
/// as a texture on 3D models ("texture": { "type": "image", "file": "Name.png" }).
/// <para><c>preview_html</c> / <c>create_html_image</c> do the same from HTML + CSS (see <see cref="HtmlRasterizer"/>): drawn by a headless browser on a transparent page, then imported the same way.</para>
/// </summary>
internal static class McpImage
{
    public static void Register(McpTools tools)
    {
        tools.AddExternal("preview_image",
            "Draws a 2D picture (badge, icon, sticker, poster, UI panel, lower third, background, pattern, text card, logo-like shape) from a JSON description and returns it as a picture WITHOUT adding anything to the project. " +
            "Layers of shapes (rect, ellipse, circle, line, polygon, star, ring, arc, path, polyline, heart, arrow), text and pictures, with gradients, patterns, strokes, shadows, glow, blur, blend modes, groups, defs and repeat. " +
            "Transparent parts are shown on a checker board. Use it to design: describe, look, fix, repeat; then call create_image with the same description. Read get_creator_guide (section 7) first.",
            ImageSchema(forCreate: false),
            (a, ct) => McpCreate.RunGated(() => PreviewAsync(a), ct));

        tools.AddExternal("create_image",
            "Draws a 2D picture from a JSON description (same as preview_image), saves it as a PNG with transparency in Documents\\SparkyEdit\\MCP Images, imports it into the asset panel as a normal image and " +
            "optionally puts it on the timeline in the same call with \"place\" (position and size in percent of the frame). If a picture with that name exists and no clip uses it, it is replaced; otherwise the new one gets a number. " +
            "Returns the picture. Read get_creator_guide (section 7) first.",
            ImageSchema(forCreate: true),
            (a, ct) => McpCreate.RunGated(() => CreateAsync(tools, a, ct), ct));

        tools.AddExternal("preview_html",
            "Draws HTML + CSS (styled text, flexbox / grid layouts, gradients, box-shadow, filters, clip-path, inline SVG, emoji, installed fonts) with a TRANSPARENT page background and returns it as a picture WITHOUT adding anything to the project. " +
            "Rendered by headless Edge / Chrome; no scripts and no network (pictures only as data: URIs or mcp-image:Name.png). By default the picture is cropped to what is drawn. " +
            "Transparent parts are shown on a checker board. Use it to design, then call create_html_image with the same arguments. Read get_creator_guide (section 8) first.",
            HtmlSchema(forCreate: false),
            (a, ct) => McpCreate.RunGated(() => PreviewHtmlAsync(a, ct), ct));

        tools.AddExternal("create_html_image",
            "Draws HTML + CSS to a transparent PNG (same as preview_html), saves it in Documents\\SparkyEdit\\MCP Images, imports it into the asset panel as a normal image and optionally puts it on the timeline in the same call with \"place\". " +
            "If a picture with that name exists and no clip uses it, it is replaced; otherwise the new one gets a number. Returns the picture. Read get_creator_guide (section 8) first.",
            HtmlSchema(forCreate: true),
            (a, ct) => McpCreate.RunGated(() => CreateHtmlAsync(tools, a, ct), ct));
    }

    private static string ImageSchema(bool forCreate) =>
        """
        {
          "type": "object",
          "properties": {
            "spec": {
              "type": "object",
              "description": "{ \"name\": \"Badge\", \"width\": 512, \"height\": 512, \"background\": \"transparent\", \"defs\": { ... }, \"layers\": [ { \"type\": \"circle\", \"r\": 200, \"fill\": { \"type\": \"radial\", \"colors\": [\"#ffd35a\", \"#e8890c\"] }, \"stroke\": \"#fff\", \"strokeWidth\": 8, \"shadow\": { \"y\": 10, \"blur\": 24 } }, { \"type\": \"text\", \"text\": \"NEW\", \"size\": 120, \"bold\": true, \"color\": \"#fff\" } ] }. Pixels, y points down, shapes are centred on x / y (default: the middle). Layer types: rect, ellipse, circle, line, polygon, star, ring, arc, path, polyline, heart, arrow, text, image, group. See get_creator_guide."
            },
        """
        + (forCreate
            ? """
              "place": {
                "type": "object",
                "description": "Optional: also put it on the timeline. { \"x\": 50, \"y\": 50 (percent of the frame from the top left, 50,50 = middle), \"width\": 30 (percent of the frame width; or \"height\": percent of the frame height; or \"scale\": raw clip scale percent), \"rotation\": 0, \"blend_mode\": \"Multiply\" (how it mixes with what is under it: Normal, Multiply, Screen, Overlay, Add ... see get_catalog > Opacity > blendMode), \"opacity\": 100, \"track\": 1, \"start\": 0, \"duration\": 5 }."
              },
              "preview_size": { "type": "integer", "description": "Longest side of the returned picture in pixels (default 768, 128-1536)." }
            """
            : """
              "max_side": { "type": "integer", "description": "Longest side of the returned picture in pixels (default 768, 128-1536). The picture is drawn at that size; nothing is saved." }
            """)
        + """
          },
          "required": ["spec"]
        }
        """;

    private static JObject? ReadSpec(JObject a, out string? problem)
    {
        problem = null;
        JToken? t = a["spec"];
        if (t?.Type == JTokenType.String)
        {
            try
            {
                t = JToken.Parse((string)t!);
            }
            catch (Newtonsoft.Json.JsonException)
            {
            }
        }
        if (t is JObject o)
            return o;
        problem = "spec has to be an object: { \"width\": 512, \"height\": 512, \"layers\": [ { \"type\": \"circle\", \"r\": 100, \"fill\": \"#ff5a36\" } ] }. See get_creator_guide.";
        return null;
    }

    private static string Describe(BuiltImage image, int fullW, int fullH)
    {
        var sb = new StringBuilder();
        sb.Append($"'{image.Name}': {fullW} x {fullH} px, {image.Layers} layer(s)");
        sb.Append(image.Transparent ? ", transparent background." : ", opaque background.");
        foreach (string w in image.Warnings)
            sb.Append("\nWarning: " + w);
        return sb.ToString();
    }

    private static (int W, int H) SpecSize(JObject spec)
    {
        double w = 1024, h = 1024;
        if (spec["size"] is JArray { Count: 2 } sz && double.TryParse(sz[0].ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sw) && double.TryParse(sz[1].ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sh))
        {
            w = sw;
            h = sh;
        }
        if (Args.Num(spec, "width") is { } w2)
            w = w2;
        if (Args.Num(spec, "height") is { } h2)
            h = h2;
        return ((int)Math.Round(w), (int)Math.Round(h));
    }

    private static Task<McpResult> PreviewAsync(JObject a) => Task.Run(() =>
    {
        JObject? spec = ReadSpec(a, out string? problem);
        if (spec == null)
            return McpResult.Error(problem!);

        int side = Math.Clamp(Args.Int(a, "max_side") ?? 768, 128, 1536);
        try
        {
            (int fw, int fh) = SpecSize(spec);
            float scale = Math.Min(1f, side / (float)Math.Max(1, Math.Max(fw, fh)));
            using BuiltImage image = ImageBuilder.Build(spec, scale);
            McpResult result = McpResult.Text(Describe(image, fw, fh) + (scale < 1f ? $"\nShown at {image.Width} x {image.Height} px; the saved picture would be {fw} x {fh}." : string.Empty));
            return result.AddImage(image.EncodePreviewPng(image.Transparent));
        }
        catch (ModelSpecException ex)
        {
            return McpResult.Error("The image description has a problem: " + ex.Message);
        }
    });

    private static async Task<McpResult> CreateAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        JObject? spec = ReadSpec(a, out string? problem);
        if (spec == null)
            return McpResult.Error(problem!);

        int side = Math.Clamp(Args.Int(a, "preview_size") ?? 768, 128, 1536);
        byte[] png;
        byte[] preview;
        string name;
        int width, height, layers;
        System.Collections.Generic.List<string> warnings;
        bool transparent;
        try
        {
            (png, preview, name, width, height, layers, transparent, warnings) = await Task.Run(() =>
            {
                using BuiltImage full = ImageBuilder.Build(spec, 1f);
                byte[] bytes = full.EncodePng();
                float scale = Math.Min(1f, side / (float)Math.Max(full.Width, full.Height));
                byte[] shown;
                if (scale < 1f)
                {
                    using BuiltImage small = ImageBuilder.Build(spec, scale);
                    shown = small.EncodePreviewPng(small.Transparent);
                }
                else
                {
                    shown = full.EncodePreviewPng(full.Transparent);
                }
                return (bytes, shown, full.Name, full.Width, full.Height, full.Layers, full.Transparent, full.Warnings);
            }, ct);
        }
        catch (ModelSpecException ex)
        {
            return McpResult.Error("The image description has a problem: " + ex.Message);
        }

        ImportResult imported = await ImportAsync(name, png);
        if (imported.Asset == null)
            return McpResult.Error(imported.Problem ?? "The picture could not be added.");
        ImageAsset asset = imported.Asset;

        var text = new StringBuilder();
        text.AppendLine($"Image added to the asset panel as \"{asset.Name}\" (asset #{asset.Id}); the file is {imported.Path}.");
        text.AppendLine($"{width} x {height} px, {layers} layer(s), {(transparent ? "transparent background" : "opaque background")}, {png.Length / 1024.0:0.#} KB.");
        foreach (string w in warnings)
            text.AppendLine("Warning: " + w);
        text.AppendLine($"As a 3D texture: \"texture\": {{ \"type\": \"image\", \"file\": \"{Path.GetFileName(imported.Path)}\" }} in create_model.");

        if (a["place"] is JObject place)
        {
            McpResult placed = await PlaceAsync(tools, place, asset, width, height, ct);
            if (placed.IsError)
                text.AppendLine("The picture is in the asset panel but it was NOT placed on the timeline:");
            text.AppendLine(TextOf(placed));
        }
        else
        {
            text.AppendLine($"Put it on the timeline: pass \"place\" next time, or run_script  ->  Sparky.Timeline.AddClip(Sparky.Assets.Get({asset.Id})!, track: 1, start: 0); then SetPosition / SetScale.");
        }

        return McpResult.Text(text.ToString().TrimEnd()).AddImage(preview);
    }

    // ------------------------------------------------------------------ HTML pictures

    private static string HtmlSchema(bool forCreate)
    {
        var props = new JObject
        {
            ["html"] = Prop("string", "The HTML to draw: a fragment (<div class='badge'>NEW</div> plus a <style> block) or a whole document. The page background is transparent, the margin is 0. HTML and CSS only: scripts do not run, nothing is loaded from the internet. Pictures: data: URIs or mcp-image:Name.png (a file from the MCP Images folder, spaces as %20). Fonts: any installed family by name (install_font first)."),
            ["width"] = Prop("integer", "Layout width in CSS pixels: what 100% and vw mean (default 1024, 16-4096). The picture itself is cropped to the content unless trim is false."),
            ["height"] = Prop("integer", "Layout height in CSS pixels (16-4096). Default: as tall as the content. Give it when the CSS uses vh or height: 100%."),
            ["scale"] = Prop("number", "Pixel density: 2 draws twice as many pixels (crisper when shown large). Default 1, 0.25-4; lowered when the picture would pass 4096 px."),
            ["trim"] = Prop("boolean", "Remove the fully transparent margins so the picture is exactly as big as what is drawn, shadows and glows included (default true). false keeps the whole width x height canvas, e.g. a full-frame 1920 x 1080 overlay."),
            ["padding"] = Prop("integer", "Transparent margin around the cropped picture in CSS px (default 0, up to 512). With selector: margin around the element."),
            ["selector"] = Prop("string", "Crop to the box of the first element matching this CSS selector (e.g. \"#card\") instead of trimming. Shadows outside the box are cut unless you add padding."),
            ["freeze_at"] = Prop("number", "Seconds: pause every CSS animation / transition at this moment before drawing (the same HTML at 0, 0.5 and 1 gives the frames of an animation).")
        };
        if (forCreate)
        {
            props["name"] = Prop("string", "Name of the picture in the asset panel (default \"HTML image\").");
            props["place"] = Prop("object", "Optional: also put it on the timeline. { \"x\": 50, \"y\": 50 (percent of the frame from the top left, 50,50 = middle), \"width\": 30 (percent of the frame width; or \"height\": percent of the frame height; or \"scale\": raw clip scale percent), \"rotation\": 0, \"blend_mode\": \"Multiply\" (how it mixes with what is under it: Normal, Multiply, Screen, Overlay, Add ... see get_catalog > Opacity > blendMode), \"opacity\": 100, \"track\": 1, \"start\": 0, \"duration\": 5 }.");
            props["preview_size"] = Prop("integer", "Longest side of the returned picture in pixels (default 768, 128-1536).");
        }
        else
        {
            props["max_side"] = Prop("integer", "Longest side of the returned picture in pixels (default 768, 128-1536). Nothing is saved.");
        }
        var schema = new JObject { ["type"] = "object", ["properties"] = props, ["required"] = new JArray("html") };
        return schema.ToString(Newtonsoft.Json.Formatting.None);
    }

    private static JObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };

    private static HtmlRenderOptions? ReadHtmlOptions(JObject a, out string? problem)
    {
        problem = null;
        string? html = Args.Str(a, "html");
        if (string.IsNullOrWhiteSpace(html))
        {
            problem = "html has to be a string with the HTML to draw, e.g. \"<div style='padding:20px 40px;border-radius:16px;background:#ff5a36;color:#fff;font:700 48px Segoe UI'>NEW</div>\". See get_creator_guide (section 8).";
            return null;
        }
        int max = ImageBuilder.MaxSide;
        return new HtmlRenderOptions
        {
            Html = html,
            Width = Math.Clamp(Args.Int(a, "width") ?? 1024, 16, max),
            Height = Args.Int(a, "height") is { } h ? Math.Clamp(h, 16, max) : null,
            Scale = Math.Clamp(Args.Num(a, "scale") ?? 1, 0.25, 4),
            Trim = Args.Bool(a, "trim") ?? true,
            Padding = Math.Clamp(Args.Int(a, "padding") ?? 0, 0, 512),
            Selector = Args.Str(a, "selector") is { Length: > 0 } sel ? sel : null,
            FreezeAt = Args.Num(a, "freeze_at") is { } f && f >= 0 ? f : null
        };
    }

    private static string DescribeHtml(HtmlRendered r, HtmlRenderOptions o)
    {
        BuiltImage f = r.Full;
        var sb = new StringBuilder();
        sb.Append($"{f.Width} x {f.Height} px, ");
        sb.Append(f.Transparent ? "transparent background" : "no transparent pixels (fully covered)");
        sb.Append(o.Selector != null ? $", cropped to \"{o.Selector}\"." : o.Trim ? ", cropped to what is drawn." : ", the whole canvas.");
        foreach (string w in r.Warnings)
            sb.Append("\nWarning: " + w);
        return sb.ToString();
    }

    private static async Task<McpResult> PreviewHtmlAsync(JObject a, CancellationToken ct)
    {
        HtmlRenderOptions? options = ReadHtmlOptions(a, out string? problem);
        if (options == null)
            return McpResult.Error(problem!);

        int side = Math.Clamp(Args.Int(a, "max_side") ?? 768, 128, 1536);
        try
        {
            using HtmlRendered rendered = await HtmlRasterizer.RenderAsync(options, "HTML preview", side, ct);
            BuiltImage shown = rendered.Shown;
            string text = DescribeHtml(rendered, options);
            if (!ReferenceEquals(shown, rendered.Full))
                text += $"\nShown at {shown.Width} x {shown.Height} px; the saved picture would be {rendered.Full.Width} x {rendered.Full.Height}.";
            return McpResult.Text(text).AddImage(shown.EncodePreviewPng(shown.Transparent));
        }
        catch (HtmlRenderException ex)
        {
            return McpResult.Error("The HTML could not be drawn: " + ex.Message);
        }
    }

    private static async Task<McpResult> CreateHtmlAsync(McpTools tools, JObject a, CancellationToken ct)
    {
        HtmlRenderOptions? options = ReadHtmlOptions(a, out string? problem);
        if (options == null)
            return McpResult.Error(problem!);

        string rawName = Args.Str(a, "name") is { Length: > 0 } n ? n : "HTML image";
        int side = Math.Clamp(Args.Int(a, "preview_size") ?? 768, 128, 1536);

        byte[] png;
        byte[] preview;
        string description;
        int width, height;
        System.Collections.Generic.List<string> warnings;
        try
        {
            using HtmlRendered rendered = await HtmlRasterizer.RenderAsync(options, rawName, side, ct);
            png = rendered.Full.EncodePng();
            BuiltImage shown = rendered.Shown;
            preview = shown.EncodePreviewPng(shown.Transparent);
            width = rendered.Full.Width;
            height = rendered.Full.Height;
            description = $"{width} x {height} px, {(rendered.Full.Transparent ? "transparent background" : "no transparent pixels (fully covered)")}, {png.Length / 1024.0:0.#} KB.";
            warnings = rendered.Warnings;
        }
        catch (HtmlRenderException ex)
        {
            return McpResult.Error("The HTML could not be drawn: " + ex.Message);
        }

        ImportResult imported = await ImportAsync(rawName, png);
        if (imported.Asset == null)
            return McpResult.Error(imported.Problem ?? "The picture could not be added.");
        ImageAsset asset = imported.Asset;

        var text = new StringBuilder();
        text.AppendLine($"Image added to the asset panel as \"{asset.Name}\" (asset #{asset.Id}); the file is {imported.Path}.");
        text.AppendLine(description);
        foreach (string w in warnings)
            text.AppendLine("Warning: " + w);
        text.AppendLine($"Use it inside other HTML as mcp-image:{Uri.EscapeDataString(Path.GetFileName(imported.Path))}, in create_image as {{ \"type\": \"image\", \"file\": \"{Path.GetFileName(imported.Path)}\" }}, or as a 3D texture: \"texture\": {{ \"type\": \"image\", \"file\": \"{Path.GetFileName(imported.Path)}\" }}.");

        if (a["place"] is JObject place)
        {
            McpResult placed = await PlaceAsync(tools, place, asset, width, height, ct);
            if (placed.IsError)
                text.AppendLine("The picture is in the asset panel but it was NOT placed on the timeline:");
            text.AppendLine(TextOf(placed));
        }
        else
        {
            text.AppendLine($"Put it on the timeline: pass \"place\" next time, or run_script  ->  Sparky.Timeline.AddClip(Sparky.Assets.Get({asset.Id})!, track: 1, start: 0); then SetPosition / SetScale.");
        }

        return McpResult.Text(text.ToString().TrimEnd()).AddImage(preview);
    }

    // ------------------------------------------------------------------ the asset

    private sealed record ImportResult(ImageAsset? Asset, string? Problem, string Path);

    /// <summary>Writes the PNG into the MCP Images folder and imports it (replacing an unused picture of the same name, else numbering the new one).</summary>
    private static async Task<ImportResult> ImportAsync(string rawName, byte[] png)
    {
        string baseName = McpCreate.SafeName(rawName);
        return await McpCreate.OnUiAsync(async () =>
        {
            string folder = ImageBuilder.ImageFolder;
            Directory.CreateDirectory(folder);

            string name = baseName;
            string path = Path.Combine(folder, name + ".png");
            for (int n = 2; ; n++)
            {
                Asset? existing = AssetsApi.Pool().FirstOrDefault(x => x.SourcePath.Length > 0 && string.Equals(Path.GetFullPath(x.SourcePath), Path.GetFullPath(path), StringComparison.OrdinalIgnoreCase));
                if (existing == null)
                    break;
                if (!AssetPlacement.IsInUse(existing))
                {
                    AssetCore.Instance.Delete([existing]);
                    break;
                }
                name = baseName + " " + n;
                path = Path.Combine(folder, name + ".png");
                if (n > 200)
                    return new ImportResult(null, "Too many versions of this picture are in use on the timeline. Choose another name.", path);
            }

            File.WriteAllBytes(path, png);
            AssetsResult loaded = await AssetCore.Instance.LoadMediaAsync([path]);
            ImageAsset? made = loaded.Images.FirstOrDefault();
            return made == null ? new ImportResult(null, "The editor could not import the generated picture.", path) : new ImportResult(made, null, path);
        });
    }

    // ------------------------------------------------------------------ placing

    private static string N(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    private static string TextOf(McpResult r) =>
        string.Join("\n", r.ToJson()["content"]?.OfType<JObject>().Select(c => (string?)c["text"]).Where(t => t != null) ?? []);

    private static async Task<McpResult> PlaceAsync(McpTools tools, JObject place, ImageAsset asset, int pixelsW, int pixelsH, CancellationToken ct)
    {
        (bool ok, string? problem, double cw, double ch) = await McpCreate.OnUiAsync(() =>
        {
            TlTimeline? timeline = TimelineContext.Instance.ActiveTimeline;
            if (timeline == null)
                return Task.FromResult<(bool, string?, double, double)>((false, "No project is open in the editor.", 0, 0));
            if (ExportJob.IsRunning)
                return Task.FromResult<(bool, string?, double, double)>((false, "An export is running: the project cannot be edited until it is finished.", 0, 0));
            (int w, int h) = ExportJob.CanvasSize(timeline.Width, timeline.Height);
            return Task.FromResult<(bool, string?, double, double)>((true, null, w, h));
        });
        if (!ok)
            return McpResult.Error(problem!);

        // a clip's Scale 100% = the picture fitted inside the frame; Position is in percent of the frame, y points down, 0,0 = the middle
        double fit = ScenePolicy.ScaleHundredIsFitToCanvas ? Math.Min(cw / pixelsW, ch / pixelsH) : 1.0;
        double scalePercent = 100.0;
        string sizeText = "fitted to the frame";
        if (Args.Num(place, "width") is { } widthPct && widthPct > 0)
        {
            scalePercent = widthPct / 100.0 * cw / (pixelsW * fit) * 100.0;
            sizeText = $"{N(widthPct)}% of the frame width";
        }
        else if (Args.Num(place, "height") is { } heightPct && heightPct > 0)
        {
            scalePercent = heightPct / 100.0 * ch / (pixelsH * fit) * 100.0;
            sizeText = $"{N(heightPct)}% of the frame height";
        }
        else if (Args.Num(place, "scale") is { } raw && raw > 0)
        {
            scalePercent = raw;
            sizeText = $"scale {N(raw)}%";
        }

        double x = Args.Num(place, "x") ?? 50, y = Args.Num(place, "y") ?? 50;
        double posX = (x - 50.0) / ScenePolicy.PositionPercentOfCanvas;
        double posY = (y - 50.0) / ScenePolicy.PositionPercentOfCanvas * (ScenePolicy.PositionYPointsDown ? 1.0 : -1.0);
        int track = Math.Max(0, Args.Int(place, "track") ?? 1);
        double start = Math.Max(0, Args.Num(place, "start") ?? 0);
        double duration = Args.Num(place, "duration") is { } d && d > 0 ? d : 5;
        double rotation = Args.Num(place, "rotation") ?? 0;
        double opacity = Args.Num(place, "opacity") ?? 100;

        var script = new StringBuilder();
        script.AppendLine($"var c = Sparky.Timeline.AddClip(Sparky.Assets.Get({asset.Id})!, track: {track}, start: {N(start)}, duration: {N(duration)});");
        script.AppendLine($"c.SetPosition({N(posX)}, {N(posY)});");
        script.AppendLine($"c.SetScale({N(scalePercent)});");
        if (Math.Abs(rotation) > 1e-6)
            script.AppendLine($"c.SetRotation({N(rotation)});");
        if (opacity < 99.999)
            script.AppendLine($"c.SetOpacity({N(Math.Clamp(opacity, 0, 100))});");
        if (Args.Str(place, "blend_mode")?.Replace("\\", string.Empty).Replace("\"", string.Empty) is { Length: > 0 } blend)
            script.AppendLine($"c.SetBlendMode(\"{blend}\");"); // a name that is not a blend mode makes the script fail with the list of valid ones

        McpResult run = await tools.RunScriptCodeAsync(script.ToString(), null, ct);
        if (run.IsError)
            return run;
        return McpResult.Text($"Placed on track {track} at {N(start)}s for {N(duration)}s, centre at {N(x)}% / {N(y)}% of the frame, {sizeText}. One undo step; screenshot_frame to look at it.");
    }
}
