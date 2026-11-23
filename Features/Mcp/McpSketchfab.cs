namespace SparkyEdit.Mcp;

using Avalonia.Threading;
using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.ScriptPanel.Api;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AssetCore = global::SparkyEdit.AssetPanel.Core;
using DownloadJob = global::SparkyEdit.Features.DownloadJob;
using DownloadState = global::SparkyEdit.Features.DownloadState;
using SettingsStore = global::SparkyEdit.Features.SettingsStore;
using SketchfabClient = global::SparkyEdit.Features.SketchfabClient;
using SketchfabDownloads = global::SparkyEdit.Features.SketchfabDownloads;
using SketchfabException = global::SparkyEdit.Features.SketchfabException;
using SketchfabLibrary = global::SparkyEdit.Features.SketchfabLibrary;
using SketchfabModel = global::SparkyEdit.Features.SketchfabModel;
using SketchfabModelInfo = global::SparkyEdit.Features.SketchfabModelInfo;
using SketchfabPage = global::SparkyEdit.Features.SketchfabPage;
using SketchfabSearchOptions = global::SparkyEdit.Features.SketchfabSearchOptions;
using SketchfabSort = global::SparkyEdit.Features.SketchfabSort;

/// <summary>
/// Lets the AI find, download, look at and use models from Sketchfab, through the same client and download queue as the Sketchfab window:
/// <list type="bullet">
/// <item><c>sketchfab_search</c>: the public search, with the preview pictures of the results sent back so the AI can SEE them;</item>
/// <item><c>sketchfab_download</c>: downloads one model (needs the user's API token from Settings, which the AI never sees), imports it into the Assets panel
/// like any 3D model, and answers with pictures of it from several sides plus its license and the credit line to use;</item>
/// <item><c>preview_model_asset</c>: pictures of any 3D model that is already in the project (downloaded or not).</item>
/// </list>
/// Placing the model on the timeline is the job of the existing tools (build_scene, run_script). Nothing here edits the timeline.
/// </summary>
internal static class McpSketchfab
{
    private static readonly Regex UidPattern = new("[0-9a-fA-F]{32}", RegexOptions.Compiled);

    /// <summary>One download at a time through the tool (the queue itself allows two; a second tool call just waits for the first).</summary>
    private static readonly SemaphoreSlim DownloadGate = new(1, 1);

    private static string? _nextUrl;

    public static void Register(McpTools tools)
    {
        tools.AddExternal("sketchfab_search",
            "Searches Sketchfab for downloadable 3D models (public search, no token needed) and returns a list with uid, name, author, triangle count and likes, plus the preview " +
            "picture of the first results so you can SEE what they look like (pictures come in list order). Only downloadable models are listed. Pick one and call sketchfab_download " +
            "with its uid. `more: true` gives the next page of the last search. Prefer models under ~100k triangles: heavy models make the preview slow.",
            """
            {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "What to look for, e.g. \"banker lamp\" or \"low poly desk\". Not needed with more: true." },
                "sort": { "type": "string", "enum": ["relevance", "most_liked", "most_viewed", "newest"], "description": "Default relevance." },
                "max_triangles": { "type": "integer", "description": "Hide models with more triangles than this (0 = no limit)." },
                "images": { "type": "integer", "description": "How many preview pictures to send back, 0-8 (default 6)." },
                "more": { "type": "boolean", "description": "The next page of the previous search instead of a new search." }
              }
            }
            """,
            SearchAsync, readOnly: true);

        tools.AddExternal("sketchfab_download",
            "Downloads a Sketchfab model, adds it to the project's Assets panel as a normal 3D model and returns pictures of it from several sides (3/4, front, right, top by default), " +
            "its size, triangle count, LICENSE and the credit line to use. Needs the user's Sketchfab API token (Settings); if it is missing the answer says so and the user has to add it. " +
            "Models already downloaded are not fetched again. Then put it in the scene with build_scene (use the asset name) or run_script: Sparky.Timeline.AddClip(Sparky.Assets.Get(<id>), track, start). " +
            "Most Sketchfab models are Creative Commons: tell the user which credit the license asks for, and do not use models whose license forbids commercial use in a commercial project.",
            """
            {
              "type": "object",
              "properties": {
                "uid": { "type": "string", "description": "The uid from sketchfab_search (32 characters), or a sketchfab.com/3d-models/... link." },
                "max_triangles": { "type": "integer", "description": "Refuse models with more triangles than this (default 200000)." },
                "allow_heavy": { "type": "boolean", "description": "Download even when the model is over max_triangles." },
                "views": { "type": "array", "description": "Optional: your own camera angles as [rotationX, rotationY, rotationZ] in degrees, up to 6. Default: 3/4, front, right, top.", "items": { "type": "array", "items": { "type": "number" } } },
                "cell": { "type": "integer", "description": "Pixels per view (default 360, 128-640)." }
              },
              "required": ["uid"]
            }
            """,
            DownloadAsync);

        tools.AddExternal("preview_model_asset",
            "Pictures of a 3D model that is already in the project's Assets panel (downloaded from Sketchfab, imported by the user or made by create_model), from several sides " +
            "(3/4, front, right, top by default), with its size, triangle count and texture size. Nothing is added or changed. Use it to LOOK at a model before placing it.",
            """
            {
              "type": "object",
              "properties": {
                "name": { "type": "string", "description": "The asset's name (exact, or part of it). Or use id." },
                "id": { "type": "integer", "description": "The asset's id." },
                "views": { "type": "array", "description": "Optional: your own camera angles as [rotationX, rotationY, rotationZ] in degrees, up to 6.", "items": { "type": "array", "items": { "type": "number" } } },
                "cell": { "type": "integer", "description": "Pixels per view (default 360, 128-640)." }
              }
            }
            """,
            PreviewAssetAsync, readOnly: true);
    }

    // ------------------------------------------------------------------ search

    private static async Task<McpResult> SearchAsync(JObject a, CancellationToken ct)
    {
        SketchfabClient client = SketchfabClient.Instance;
        string query = (Args.Str(a, "query") ?? string.Empty).Trim();
        bool more = Args.Bool(a, "more") ?? false;
        int maxTriangles = Math.Max(0, Args.Int(a, "max_triangles") ?? 0);
        int imageCount = Math.Clamp(Args.Int(a, "images") ?? 6, 0, 8);

        SketchfabSort sort = (Args.Str(a, "sort") ?? "relevance").Trim().ToLowerInvariant() switch
        {
            "most_liked" or "liked" or "likes" => SketchfabSort.MostLiked,
            "most_viewed" or "viewed" or "views" => SketchfabSort.MostViewed,
            "newest" or "new" => SketchfabSort.Newest,
            _ => SketchfabSort.Relevance,
        };

        SketchfabPage page;
        try
        {
            if (more)
            {
                string? next = _nextUrl;
                if (next == null)
                    return McpResult.Error("There is no next page: run a search first, and the last page has been reached when no \"more\" hint is shown.");
                page = await client.NextPageAsync(next, ct);
            }
            else
            {
                if (query.Length == 0)
                    return McpResult.Error("Give a query, e.g. { \"query\": \"banker lamp\" }.");
                page = await client.SearchAsync(new SketchfabSearchOptions(query, sort, DownloadableOnly: true), ct);
            }
        }
        catch (SketchfabException ex)
        {
            return McpResult.Error(ex.Message);
        }

        _nextUrl = page.NextUrl;

        List<SketchfabModel> models = page.Models.Where(m => m.IsDownloadable && (maxTriangles <= 0 || m.FaceCount <= maxTriangles)).ToList();
        int hidden = page.Models.Count - models.Count;

        var text = new StringBuilder();
        text.AppendLine(more ? "Next page of the Sketchfab search:" : $"Sketchfab: {models.Count} downloadable model(s) for \"{query}\"" + (maxTriangles > 0 ? $" with at most {maxTriangles:N0} triangles" : string.Empty) + ":");
        if (models.Count == 0)
            text.AppendLine("(nothing on this page" + (hidden > 0 ? $"; {hidden} hidden by max_triangles" : string.Empty) + ")");

        for (int i = 0; i < models.Count; i++)
        {
            SketchfabModel m = models[i];
            bool have = await Task.Run(() => SketchfabLibrary.FindFile(m.Uid) != null);
            text.AppendLine($"{i + 1}. uid {m.Uid} | \"{m.Name}\" by {(m.Author.Length > 0 ? m.Author : "?")} | {m.FaceCount:N0} triangles | {m.LikeCount:N0} likes | {m.ViewCount:N0} views" + (have ? " | already downloaded" : string.Empty));
        }

        if (hidden > 0 && models.Count > 0)
            text.AppendLine($"({hidden} more on this page hidden by max_triangles.)");
        if (page.NextUrl != null)
            text.AppendLine("More results: call sketchfab_search again with { \"more\": true }.");
        text.AppendLine("Download one with sketchfab_download { \"uid\": \"<uid>\" }. The license is shown when you download it.");

        McpResult result = McpResult.Text(text.ToString().TrimEnd());

        if (imageCount > 0 && models.Count > 0)
        {
            List<SketchfabModel> shown = models.Take(imageCount).ToList();
            byte[]?[] pictures = await Task.WhenAll(shown.Select(m => client.TryGetBytesAsync(m.PreviewUrl.Length > 0 ? m.PreviewUrl : m.ThumbnailUrl, ct)));
            for (int i = 0; i < shown.Count; i++)
            {
                string? mime = pictures[i] is { } bytes ? MimeOf(bytes) : null;
                if (mime == null)
                    continue;
                result.AddText($"{i + 1}. {shown[i].Name} ({shown[i].FaceCount:N0} triangles)");
                result.AddImage(pictures[i]!, mime);
            }
        }

        return result;
    }

    // ------------------------------------------------------------------ download

    private static async Task<McpResult> DownloadAsync(JObject a, CancellationToken ct)
    {
        string raw = (Args.Str(a, "uid") ?? string.Empty).Trim();
        MatchCollection found = UidPattern.Matches(raw);
        if (found.Count == 0)
            return McpResult.Error("uid has to be the 32 character id from sketchfab_search, or a sketchfab.com model link.");
        string uid = found[^1].Value.ToLowerInvariant();

        string token = await Dispatcher.UIThread.InvokeAsync(() => SettingsStore.Instance.Current.SketchfabApiToken);
        bool haveFile = await Task.Run(() => SketchfabLibrary.FindFile(uid) != null);
        if (string.IsNullOrWhiteSpace(token) && !haveFile)
            return McpResult.Error("Downloading from Sketchfab needs the user's Sketchfab API token, and none is saved. Ask the user to open Settings, paste their token in the Sketchfab section " +
                                   "(sketchfab.com/settings/password shows it; a free account has one), and then try again. Do not ask them to paste the token into the chat.");

        SketchfabClient client = SketchfabClient.Instance;
        SketchfabModelInfo info;
        try
        {
            info = await client.GetModelAsync(uid, ct);
        }
        catch (SketchfabException ex)
        {
            return McpResult.Error(ex.Message);
        }
        SketchfabModel model = info.Model;

        if (!model.IsDownloadable)
            return McpResult.Error($"\"{model.Name}\" cannot be downloaded (the author turned downloads off, or it is a paid model). Pick another one from sketchfab_search.");

        int maxTriangles = Math.Max(1, Args.Int(a, "max_triangles") ?? 200_000);
        if (!(Args.Bool(a, "allow_heavy") ?? false) && model.FaceCount > maxTriangles)
            return McpResult.Error($"\"{model.Name}\" has {model.FaceCount:N0} triangles, over the limit of {maxTriangles:N0}: it would make the preview slow. " +
                                   "Pick a lighter model, or call again with allow_heavy: true (or a higher max_triangles) if the user really wants it.");

        if (!await DownloadGate.WaitAsync(TimeSpan.FromSeconds(30), ct))
            return McpResult.Error("Another Sketchfab download is still running. Try again in a moment.");
        try
        {
            // Start and wait on the UI thread (the queue is a UI thread object); the file is fetched in the background as usual.
            DownloadJob job = await McpCreate.OnUiAsync(async () =>
            {
                DownloadJob j = SketchfabDownloads.Instance.Start(model, addToAssets: false);
                if (!j.IsActive)
                    return j;

                var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                void OnChanged(DownloadJob changed)
                {
                    if (!changed.IsActive)
                        done.TrySetResult(true);
                }

                j.Changed += OnChanged;
                try
                {
                    if (j.IsActive)
                    {
                        try
                        {
                            await done.Task.WaitAsync(TimeSpan.FromMinutes(10), ct);
                        }
                        catch (TimeoutException)
                        {
                        }
                    }
                }
                finally
                {
                    j.Changed -= OnChanged;
                }
                return j;
            });

            if (job.State == DownloadState.Failed)
                return McpResult.Error($"The download of \"{model.Name}\" failed: {job.Error ?? "unknown error"}");
            if (job.State == DownloadState.Canceled)
                return McpResult.Error($"The download of \"{model.Name}\" was cancelled.");
            if (job.IsActive || job.FilePath == null)
                return McpResult.Text($"\"{model.Name}\" is still downloading ({(int)(job.Progress * 100)}%). Call sketchfab_download again with the same uid to wait for it.");

            string path = Path.GetFullPath(job.FilePath);
            ModelAsset? asset = await McpCreate.OnUiAsync(async () =>
            {
                Asset? existing = AssetsApi.Pool().FirstOrDefault(x => x is ModelAsset && x.SourcePath.Length > 0 && string.Equals(Path.GetFullPath(x.SourcePath), path, StringComparison.OrdinalIgnoreCase));
                if (existing is ModelAsset reused)
                    return reused;
                AssetsResult loaded = await AssetCore.Instance.LoadMediaAsync([path]);
                return loaded.Models.FirstOrDefault();
            });
            if (asset == null)
                return McpResult.Error($"\"{model.Name}\" was downloaded to {path} but the editor could not import it as a 3D model (damaged file, or no glTF inside).");

            return await DescribeAndShowAsync(asset, a, info);
        }
        finally
        {
            DownloadGate.Release();
        }
    }

    // ------------------------------------------------------------------ preview of an asset

    private static async Task<McpResult> PreviewAssetAsync(JObject a, CancellationToken ct)
    {
        int? id = Args.Int(a, "id");
        string name = (Args.Str(a, "name") ?? string.Empty).Trim();

        List<ModelAsset> all = await McpCreate.OnUiAsync(() => Task.FromResult(AssetsApi.Pool().OfType<ModelAsset>().ToList()));
        ModelAsset? asset = null;
        if (id != null)
            asset = all.FirstOrDefault(x => x.Id == id.Value);
        if (asset == null && name.Length > 0)
            asset = all.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase)) ?? all.FirstOrDefault(x => x.Name.Contains(name, StringComparison.OrdinalIgnoreCase));
        if (asset == null)
            return McpResult.Error("No such 3D model asset. The models in the project: " + (all.Count == 0 ? "(none)" : string.Join(", ", all.Select(x => $"\"{x.Name}\" (id {x.Id})").Take(40))) + ".");

        return await DescribeAndShowAsync(asset, a, info: null);
    }

    // ------------------------------------------------------------------ shared

    private static async Task<McpResult> DescribeAndShowAsync(ModelAsset asset, JObject a, SketchfabModelInfo? info)
    {
        string? loadError = null;
        ModelData? data = await Task.Run(() => ModelImporter.TryLoad(asset, out loadError));
        if (data == null)
            return McpResult.Error($"\"{asset.Name}\" (asset #{asset.Id}) could not be read: {loadError ?? "unknown error"}");

        var text = new StringBuilder();
        if (info != null)
            text.AppendLine($"Downloaded \"{info.Model.Name}\" and added it to the asset panel as \"{asset.Name}\" (asset #{asset.Id}).");
        else
            text.AppendLine($"3D model \"{asset.Name}\" (asset #{asset.Id}).");

        Vector3 s = data.Size;
        double textureBytes = data.Parts.Select(p => p.Material.Texture).Where(t => t != null).Distinct().Sum(t => (double)t!.Rgba.Length);
        text.AppendLine($"{data.TriangleCount:N0} triangles, {data.VertexCount:N0} vertices, {data.Parts.Count} part(s). Size in the file's own units: {Num(s.X)} x {Num(s.Y)} x {Num(s.Z)} (x, y = up, z = toward the viewer). " +
                        (textureBytes > 0 ? $"Textures {textureBytes / 1024 / 1024:0.#} MB. " : "No textures. ") +
                        "Units are often NOT metres: check the size against the other things in the scene (scene_report) and use the model's scale setting if it is far off.");

        if (info != null)
        {
            string license = info.License.Length > 0 ? info.License : "unknown (check the model page)";
            string author = info.Model.Author.Length > 0 ? info.Model.Author : "the author";
            text.AppendLine($"License: {license}. Source: {info.Model.ViewerUrl}");
            text.AppendLine($"Credit line: \"{info.Model.Name}\" by {author} ({info.Model.ViewerUrl}), {license}. Tell the user to put it in the video's description or end credits if the license asks for attribution.");
            if (license.Contains("NonCommercial", StringComparison.OrdinalIgnoreCase) || license.Contains("Non-Commercial", StringComparison.OrdinalIgnoreCase))
                text.AppendLine("WARNING: this license does not allow commercial use. Tell the user before using it in a monetised video.");
            if (license.Contains("NoDerivs", StringComparison.OrdinalIgnoreCase) || license.Contains("NoDerivatives", StringComparison.OrdinalIgnoreCase))
                text.AppendLine("NOTE: this license does not allow changed versions of the model (scaling and placing it is normally fine, editing the mesh is not).");
            if (license.Contains("Editorial", StringComparison.OrdinalIgnoreCase))
                text.AppendLine("WARNING: editorial use license: only for news / educational content. Tell the user before using it elsewhere.");
        }

        text.AppendLine($"Put it in the scene: build_scene with the asset name \"{asset.Name}\", or run_script  ->  Sparky.Timeline.AddClip(Sparky.Assets.Get({asset.Id}), track: 1, start: 0);  then screenshot_frame.");

        McpResult result = McpResult.Text(text.ToString().TrimEnd());

        int cell = Math.Clamp(Args.Int(a, "cell") ?? 360, 128, 640);
        List<Vector3> views = McpCreate.ReadViews(a);
        string? drawError = null;
        byte[]? png = await Task.Run(() =>
        {
            try
            {
                return McpCreate.ComposeViews(data, views, cell);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or ArgumentException or InvalidOperationException)
            {
                drawError = ex.Message;
                return null;
            }
        });

        if (png != null)
            result.AddText("Views, left to right then down: " + string.Join("; ", views.Select(v => $"rotation ({Num(v.X)}, {Num(v.Y)}, {Num(v.Z)})")) + ". (Defaults: 3/4, front, right side, top.)").AddImage(png);
        else
            result.AddText("The picture could not be drawn: " + drawError);
        return result;
    }

    private static string Num(float v) => v.ToString("0.###", CultureInfo.InvariantCulture);

    /// <summary>The picture type from the first bytes (Sketchfab sends JPEG, sometimes PNG / WebP). Null for anything else: it is not sent.</summary>
    private static string? MimeOf(byte[] b)
    {
        if (b.Length > 12 && b[0] == 0xFF && b[1] == 0xD8)
            return "image/jpeg";
        if (b.Length > 12 && b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47)
            return "image/png";
        if (b.Length > 12 && b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F' && b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P')
            return "image/webp";
        return null;
    }
}
