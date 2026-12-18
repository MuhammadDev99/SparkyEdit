namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using SparkyEdit.AssetPanel;
using SparkyEdit.EffectControlsPanel;
using SparkyEdit.Features;
using SparkyEdit.FontsPanel;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Font tools for SparkyEdit's MCP server: the same things the Fonts panel does. Search the Google Fonts families, install one for the current Windows user,
/// remove one, see which families the Text tool can use, and bring the Fonts tab to the front (so screenshot_window shows it).
/// The families come from Fontsource's list and the files from the Google Fonts repository: no API key anywhere.
/// </summary>
internal static class McpFonts
{
    private const int DefaultLimit = 25;
    private const int MaxLimit = 100;

    private static readonly string[] Categories = ["sans-serif", "serif", "display", "handwriting", "monospace"];

    public static void Register(McpTools tools)
    {
        tools.AddExternal(
            "search_fonts",
            "Searches the Google Fonts families that can be installed (about 1,500; the same list as the Fonts panel). Returns id, family, category, whether it is a variable font, " +
            "whether it is installed through SparkyEdit (installed) and whether the Text tool can already use it (inTextTool). Install one with install_font.",
            """
            {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "Part of the family name, e.g. \"mono\" or \"playfair\". Empty = everything." },
                "category": { "type": "string", "enum": ["sans-serif", "serif", "display", "handwriting", "monospace"], "description": "Only this kind of font." },
                "installed_only": { "type": "boolean", "description": "Only the families installed through SparkyEdit (default false)." },
                "limit": { "type": "integer", "description": "How many to return (default 25, at most 100)." }
              }
            }
            """,
            (a, ct) => SearchAsync(a, ct));

        tools.AddExternal(
            "install_font",
            "Downloads a Google Fonts family (the complete original TTF files) and installs it for the current Windows user (no administrator rights). Waits until it is finished. " +
            "The Text tool reads the list of fonts when SparkyEdit starts, so the family can be chosen in it after SparkyEdit is restarted. Use search_fonts to find the id.",
            """
            {
              "type": "object",
              "properties": {
                "font": { "type": "string", "description": "The id from search_fonts (e.g. \"open-sans\") or the family name (e.g. \"Open Sans\")." }
              },
              "required": ["font"]
            }
            """,
            (a, ct) => InstallAsync(a, ct));

        tools.AddExternal(
            "remove_font",
            "Removes a family that was installed through SparkyEdit (only the files SparkyEdit put there itself). Text clips that use it fall back to another font after the next restart.",
            """
            {
              "type": "object",
              "properties": {
                "font": { "type": "string", "description": "The id from search_fonts or the family name." }
              },
              "required": ["font"]
            }
            """,
            (a, ct) => RemoveAsync(a, ct));

        tools.AddExternal(
            "list_text_fonts",
            "Lists the font families the Text tool can use right now (every font Windows has, loaded when SparkyEdit started), with their index. " +
            "A text clip's Font parameter holds that index in this sorted list, so it can shift when fonts are installed or removed.",
            """
            {
              "type": "object",
              "properties": {
                "filter": { "type": "string", "description": "Only families whose name contains this text." },
                "limit": { "type": "integer", "description": "How many to return (default 200)." }
              }
            }
            """,
            (a, _) => ListTextFontsAsync(a));

        tools.AddExternal(
            "show_fonts_panel",
            "Brings the Fonts tab to the front, optionally with a search and a category filled in, so screenshot_window shows it the way a person sees it.",
            """
            {
              "type": "object",
              "properties": {
                "query": { "type": "string", "description": "Text for the search box." },
                "category": { "type": "string", "enum": ["sans-serif", "serif", "display", "handwriting", "monospace"] }
              }
            }
            """,
            (a, _) => ShowPanelAsync(a));
    }

    // ------------------------------------------------------------------ search_fonts

    private static async Task<McpResult> SearchAsync(JObject a, CancellationToken ct)
    {
        try
        {
            IReadOnlyList<FontEntry> catalog = await FontsClient.Instance.GetCatalogAsync(ct);
            HashSet<string> installed = await Task.Run(FontsInstaller.InstalledIds, ct);

            string query = (Args.Str(a, "query") ?? string.Empty).Trim();
            string? category = Args.Str(a, "category");
            bool installedOnly = Args.Bool(a, "installed_only") ?? false;
            int limit = Math.Clamp(Args.Int(a, "limit") ?? DefaultLimit, 1, MaxLimit);

            if (category != null && !Categories.Contains(category, StringComparer.OrdinalIgnoreCase))
                return McpResult.Error("category has to be one of: " + string.Join(", ", Categories) + ".");

            List<FontEntry> found = catalog
                .Where(f => query.Length == 0 || f.Family.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Where(f => category == null || f.Category.Equals(category, StringComparison.OrdinalIgnoreCase))
                .Where(f => !installedOnly || installed.Contains(f.Id))
                .ToList();

            var root = new JObject
            {
                ["total"] = found.Count,
                ["shown"] = Math.Min(limit, found.Count),
                ["fonts"] = new JArray(found.Take(limit).Select(f => new JObject
                {
                    ["id"] = f.Id,
                    ["family"] = f.Family,
                    ["category"] = f.Category,
                    ["variable"] = f.IsVariable,
                    ["installed"] = installed.Contains(f.Id),
                    ["inTextTool"] = TextFonts.IndexOf(f.Family) >= 0,
                })),
            };

            return McpResult.Text(root.ToString(Newtonsoft.Json.Formatting.Indented));
        }
        catch (FontsException ex)
        {
            return McpResult.Error(ex.Message);
        }
    }

    // ------------------------------------------------------------------ install_font / remove_font

    private static Task<McpResult> InstallAsync(JObject a, CancellationToken ct) => McpCreate.OnUiAsync(async () =>
    {
        if (!FontsInstaller.IsSupported)
            return McpResult.Error("Installing fonts is only supported on Windows.");

        try
        {
            FontEntry? entry = await ResolveAsync(a, ct);
            if (entry == null)
                return McpResult.Error(NotFoundMessage(a));

            HashSet<string> installed = await Task.Run(FontsInstaller.InstalledIds, ct);
            if (installed.Contains(entry.Id))
                return McpResult.Text($"{entry.Family} is already installed.");

            FontJob job = FontsDownloads.Instance.Start(entry);
            await job.Completion.WaitAsync(ct);

            return job.State switch
            {
                DownloadState.Done => McpResult.Text($"Installed {entry.Family} (id {entry.Id}) for the current Windows user. " +
                    "The Text tool lists fonts when SparkyEdit starts, so restart SparkyEdit before choosing it there."),
                DownloadState.Canceled => McpResult.Error($"The installation of {entry.Family} was cancelled."),
                _ => McpResult.Error($"Could not install {entry.Family}: {job.Error ?? "unknown error"}"),
            };
        }
        catch (FontsException ex)
        {
            return McpResult.Error(ex.Message);
        }
    });

    private static Task<McpResult> RemoveAsync(JObject a, CancellationToken ct) => McpCreate.OnUiAsync(async () =>
    {
        try
        {
            FontEntry? entry = await ResolveAsync(a, ct);
            if (entry == null)
                return McpResult.Error(NotFoundMessage(a));

            HashSet<string> installed = await Task.Run(FontsInstaller.InstalledIds, ct);
            if (!installed.Contains(entry.Id))
                return McpResult.Error($"{entry.Family} was not installed through SparkyEdit, so it is not removed.");

            await FontsDownloads.Instance.UninstallAsync(entry);
            return McpResult.Text($"Removed {entry.Family}. Text clips that use it show another font after SparkyEdit is restarted.");
        }
        catch (FontsException ex)
        {
            return McpResult.Error(ex.Message);
        }
    });

    private static string NotFoundMessage(JObject a) =>
        $"No font \"{Args.Str(a, "font")}\" in the list. Use search_fonts to find the id.";

    /// <summary>The family named by an id ("open-sans") or by its name ("Open Sans", any case), or null.</summary>
    private static async Task<FontEntry?> ResolveAsync(JObject a, CancellationToken ct)
    {
        string wanted = (Args.Str(a, "font") ?? string.Empty).Trim();
        if (wanted.Length == 0)
            return null;

        IReadOnlyList<FontEntry> catalog = await FontsClient.Instance.GetCatalogAsync(ct);
        string asId = wanted.ToLowerInvariant().Replace(' ', '-');
        return catalog.FirstOrDefault(f => f.Id.Equals(asId, StringComparison.OrdinalIgnoreCase))
            ?? catalog.FirstOrDefault(f => f.Family.Equals(wanted, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ list_text_fonts / show_fonts_panel

    private static Task<McpResult> ListTextFontsAsync(JObject a) => McpCreate.OnUiAsync(() =>
    {
        string filter = (Args.Str(a, "filter") ?? string.Empty).Trim();
        int limit = Math.Clamp(Args.Int(a, "limit") ?? 200, 1, 2000);

        var matches = new List<JObject>();
        int total = 0;
        for (int i = 0; i < TextFonts.Names.Count; i++)
        {
            string name = TextFonts.Names[i];
            if (filter.Length > 0 && !name.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;

            total++;
            if (matches.Count < limit)
                matches.Add(new JObject { ["index"] = i, ["family"] = name });
        }

        var root = new JObject
        {
            ["total"] = total,
            ["shown"] = matches.Count,
            ["defaultIndex"] = TextFonts.DefaultIndex,
            ["fonts"] = new JArray(matches),
        };
        return Task.FromResult(McpResult.Text(root.ToString(Newtonsoft.Json.Formatting.Indented)));
    });

    private static Task<McpResult> ShowPanelAsync(JObject a) => McpCreate.OnUiAsync(() =>
    {
        string? category = Args.Str(a, "category");
        if (category != null && !Categories.Contains(category, StringComparer.OrdinalIgnoreCase))
            return Task.FromResult(McpResult.Error("category has to be one of: " + string.Join(", ", Categories) + "."));

        global::SparkyEdit.Features.DockWorkspaceManager? workspace = global::SparkyEdit.Features.DockWorkspaceManager.Current;
        FontsPanelControl? panel = FontsPanelControl.Current;
        if (workspace == null || panel == null)
            return Task.FromResult(McpResult.Error("The editor is not ready yet."));

        workspace.FocusOrOpenPanel(global::SparkyEdit.EffectControlsPanel.ToolPanels.IdOf(global::SparkyEdit.EffectControlsPanel.LeftPanelTab.Fonts));
        if (!string.IsNullOrWhiteSpace(Args.Str(a, "query")) || category != null)
            panel.ShowSearch(Args.Str(a, "query"), category);

        return Task.FromResult(McpResult.Text("The Fonts panel is open. Call screenshot_window to see it."));
    });
}
