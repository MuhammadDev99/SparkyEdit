using SparkyEdit.AssetPanel;
using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Features;

/// <summary>
/// Keeps TimelineViewState.Clips in lockstep with the engine.
/// Called by SyncManager on the UI thread with the diff from ChangeTracker.
/// </summary>
public class ClipSync : IUISyncable<Clip>, ISingleton<ClipSync>
{
    public static ClipSync Instance { get; } = new();

    private readonly List<ClipViewState> _views = [];
    private readonly Dictionary<Clip, ClipViewState> _byClip = [];

    private ClipSync() { }

    /// <summary>The view state of a clip (null-safe lookup for interactions that drive preview fields).</summary>
    public bool TryGetView(Clip clip, out ClipViewState view)
    {
        if (_byClip.TryGetValue(clip, out var found))
        {
            view = found;
            return true;
        }

        view = null!;
        return false;
    }

    public void Add(IReadOnlyList<Clip> items)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null)
            return;

        for (int i = 0; i < items.Count; i++)
        {
            Clip clip = items[i];
            if (_byClip.ContainsKey(clip))
                continue;

            var view = ClipViewFactory.Create(clip);
            _byClip[clip] = view;
            _views.Add(view);
        }

        state.Clips = _views;
    }

    /// <summary>Re-reads every clip's title from its asset (a sequence / asset was renamed) so the canvas draws the new name.</summary>
    public void RefreshTitles()
    {
        for (int i = 0; i < _views.Count; i++)
        {
            ClipViewState view = _views[i];
            view.Title = ClipViewFactory.ResolveTitle(view.Model);
        }
    }

    /// <summary>Forgets every view (project open: the next <see cref="Add"/> builds them for the new timeline).</summary>
    public void Reset()
    {
        _views.Clear();
        _byClip.Clear();
        if (TimelineContext.Instance.ActiveState is { } state)
            state.Clips = _views;
    }

    public void Remove(IReadOnlyList<Clip> items)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null)
            return;

        HashSet<ClipViewState> gone = new(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            if (_byClip.Remove(items[i], out var view))
                gone.Add(view);
        }

        if (gone.Count > 0)
            _views.RemoveAll(gone.Contains);

        state.Clips = _views;
    }

    /// <summary>Re-reads the cache paths of every clip's asset (the media cache was rebuilt after the clips were drawn).</summary>
    public void RefreshMedia()
    {
        foreach (var (clip, view) in _byClip)
        {
            switch (clip.Asset)
            {
                case VideoAsset v when clip.Type == ClipType.Video:
                    view.PosterPath = v.ThumbnailMetadata?.FilePath;
                    view.Filmstrip = v.FilmstripInfo;
                    break;

                case AudioAsset a when clip.Type == ClipType.Audio:
                    view.PeakFilePath = a.PeaksPath;
                    break;

                case ImageAsset i when clip.Type == ClipType.Image:
                    view.PosterPath = (i.ThumbnailMetadata ?? i.ProxyMetadata)?.FilePath;
                    break;
            }
        }
    }

    public void Refresh(IReadOnlyList<Clip> items)
    {
        for (int i = 0; i < items.Count; i++)
        {
            Clip clip = items[i];
            if (_byClip.TryGetValue(clip, out var view))
            {
                view.ClipHighlightArea = clip.SelectType;
                view.Title = ClipViewFactory.ResolveTitle(clip);
            }
        }
    }
}

/// <summary>Builds the UI-side state for a clip from its Asset (the single place that knows how).</summary>
public static class ClipViewFactory
{
    /// <summary>The name shown on a clip: the asset's name, else its source file name, else "Unknown".</summary>
    public static string ResolveTitle(Clip clip)
    {
        Asset? asset = clip.Asset;
        if (asset == null)
            return "Unknown";

        if (!string.IsNullOrWhiteSpace(asset.Name))
            return asset.Name;

        string? fileName = asset switch
        {
            VideoAsset v => v.Metadata?.FileName,
            AudioAsset a => a.Metadata?.FileName,
            ImageAsset i => i.Metadata?.FileName,
            _ => null,
        };
        if (string.IsNullOrWhiteSpace(fileName) && !string.IsNullOrWhiteSpace(asset.SourcePath))
            fileName = System.IO.Path.GetFileName(asset.SourcePath);

        return string.IsNullOrWhiteSpace(fileName) ? "Unknown" : fileName;
    }
    public static ClipViewState Create(Clip clip)
    {
        var view = new ClipViewState
        {
            Model = clip,
            Title = ResolveTitle(clip),
            ClipHighlightArea = clip.SelectType,
            FilmstripMode = FilmstripDisplayMode.None,
        };

        switch (clip.Asset)
        {
            case VideoAsset v when clip.Type == ClipType.Video:
                view.PosterPath = v.ThumbnailMetadata?.FilePath;
                view.Filmstrip = v.FilmstripInfo;
                view.FilmstripMode = SettingsStore.Instance.Current.ClipVideoFilmstripLook.ToDisplayMode();
                break;

            case AudioAsset a when clip.Type == ClipType.Audio:
                view.PeakFilePath = a.PeaksPath;
                break;

            case ImageAsset i when clip.Type == ClipType.Image:
                view.PosterPath = (i.ThumbnailMetadata ?? i.ProxyMetadata)?.FilePath;
                view.FilmstripMode = FilmstripDisplayMode.HeadFrameOnly;
                break;
        }

        return view;
    }
}