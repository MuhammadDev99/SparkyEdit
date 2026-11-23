namespace SparkyEdit.ParticlePanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using AssetCore = SparkyEdit.AssetPanel.Core;
using AssetPlacement = global::SparkyEdit.TimelinePanel.Features.AssetPlacement;
using TCore = global::SparkyEdit.TimelinePanel.Core;

/// <summary>
/// The "Particles" tab: smoke, fire, sparks, clouds, fog ... as a real clip. Every preset is a <c>.spparticle</c> file (see <see cref="ParticleLibrary"/>): the buttons below are made from the files, grouped by their category. A button adds an emitter to the asset panel AND puts a clip of it on the timeline at the playhead (an image clip whose asset is an
/// emitter, drawn per frame by <see cref="ParticleRenderer"/>). The clip is an ordinary clip: Transform, Opacity, 2D / 3D, effects and transitions work on it unchanged, and its look (shape, rate, wind, colours ...)
/// is its Particles effect in the Effect Controls panel, keyframable and per clip (see <see cref="ParticleStyling"/>).
/// <para>
/// The view is the <b>Library</b> (see <see cref="ParticleLibraryView"/>): a card per preset with a thumbnail drawn by the real particle renderer and a scrub preview
/// (move the pointer across a card), a tab per category. <b>Base</b> is a blank emitter to shape into anything in the Effect Controls.
/// </para>
/// </summary>
public sealed class ParticlePanelControl : Border
{
    private readonly Func<IReadOnlyList<string>, Task> _import;
    private readonly TextBlock _hint;
    private readonly ParticleLibraryView _library;
    private bool _adding;

    /// <param name="import">The asset panel's import (a file path in, an asset out): how a new emitter gets into the pool.</param>
    public ParticlePanelControl(Func<IReadOnlyList<string>, Task> import)
    {
        _import = import;
        Background = ThemeColors.Neutral[1];

        // (the status line is shown by the library; the text below is what a click on a card reports into it)
        _hint = new TextBlock { Text = string.Empty };

        // The Library: a card per preset with a real thumbnail and a scrub preview (see ParticleLibraryView). "Base" is the blank starting point to shape into anything.
        _library = new ParticleLibraryView(AddFromLibraryAsync, ApplyFromLibrary, PlaceFromLibraryAsync);

        Child = _library;

        // Taking a field takes the keyboard like the other tabs of this column
        AddHandler(PointerPressedEvent, (_, _) => global::SparkyEdit.SparkyContext.FocusedPanel = global::SparkyEdit.AppPanel.Effects, Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private async Task AddFromLibraryAsync(ParticlePreset preset)
    {
        await AddEmitterAsync(preset);
        _library.Status = _hint.Text ?? string.Empty;
    }

    /// <summary>A card was dropped on the timeline: the particles go where it was dropped.</summary>
    private async Task PlaceFromLibraryAsync(ParticlePreset preset, int? frame, int? track)
    {
        await AddEmitterAsync(preset, frame, track);
        _library.Status = _hint.Text ?? string.Empty;
    }

    private void ApplyFromLibrary(ParticlePreset preset)
    {
        ApplyToSelected(preset);
        _library.Status = _hint.Text ?? string.Empty;
    }

    // ------------------------------------------------------------------ the look of clips

    /// <summary>Gives the selected particle clips the look of a preset, as one undo step.</summary>
    private void ApplyToSelected(ParticlePreset preset)
    {
        try
        {
            IReadOnlyList<TCore.Clip> selected = TCore.TimelineEditor.Clips.GetSelected();
            int applied = ParticleStyling.ApplyPreset(selected, preset.Id);
            _hint.Text = applied > 0
                ? $"{preset.Name}: {applied} particle clip{(applied == 1 ? "" : "s")} changed."
                : "Select a particle clip on the timeline first (a clip on a locked track is left alone).";
        }
        catch (Exception ex)
        {
            _hint.Text = $"Could not change the look: {ex.Message}";
        }
    }

    // ------------------------------------------------------------------ new emitter

    private static IEnumerable<ImageAsset> Emitters() => AssetCore.Instance.GetProjectItems().Images.Where(i => i.ParticleJson != null);

    /// <summary>
    /// Adds an emitter: a Quad-like white picture (see <see cref="QuadCarrier"/>, one file per emitter because the asset panel does not take one file twice) imported the normal way, given the
    /// look of <paramref name="preset"/>, and put on the timeline as a clip (one undo step), which is then the selection. Without <paramref name="frame"/> it goes at the playhead (the button, a double click),
    /// with it where a drag was dropped (<paramref name="track"/> is the track under the pointer).
    /// </summary>
    private async Task AddEmitterAsync(ParticlePreset preset, int? frame = null, int? track = null)
    {
        if (_adding)
            return;
        _adding = true;
        try
        {
            string path;
            try
            {
                var images = AssetCore.Instance.GetProjectItems().Images;
                int n = 1;
                while (true)
                {
                    string fileName = n == 1 ? "Particles.png" : $"Particles {n}.png";
                    string candidate = System.IO.Path.Combine(QuadCarrier.Folder, fileName);
                    if (!images.Any(i => string.Equals(i.SourcePath, candidate, StringComparison.OrdinalIgnoreCase)))
                    {
                        path = QuadCarrier.Ensure(fileName);
                        break;
                    }
                    n++;
                }
            }
            catch (Exception ex)
            {
                _hint.Text = $"Could not create the emitter's picture: {ex.Message}";
                return;
            }

            await _import([path]);

            ImageAsset? asset = AssetCore.Instance.GetProjectItems().Images.FirstOrDefault(i => string.Equals(i.SourcePath, path, StringComparison.OrdinalIgnoreCase));
            if (asset == null)
            {
                _hint.Text = "The emitter could not be added to the assets.";
                return;
            }

            // the asset carries the preset's look (a clip made from it starts with it, with a seed of its own)
            asset.ParticleJson = preset.Settings.ToJson();

            var used = new HashSet<string>(Emitters().Where(e => !ReferenceEquals(e, asset)).Select(e => e.Name), StringComparer.OrdinalIgnoreCase);
            string name = preset.Name;
            for (int i = 2; used.Contains(name); i++)
                name = $"{preset.Name} {i}";
            asset.Name = name;
            AssetCore.Instance.NotifyRenamed(asset);
            AssetCore.Instance.NotifyParticlesChanged(asset);

            AssetPlacement.PlaceAt([asset], frame, track);
            SelectClipsOf(asset);
            _hint.Text = $"{name} is on the timeline. Move or scale it like any clip; its particles are in the Effect Controls panel.";
        }
        finally
        {
            _adding = false;
        }
    }

    /// <summary>Makes the clip(s) that play <paramref name="asset"/> the selection, so the Effect Controls panel shows their Particles right away.</summary>
    private static void SelectClipsOf(ImageAsset asset)
    {
        try
        {
            List<TCore.SelectClip> changes = [];
            bool any = false;
            foreach (TCore.Clip clip in TCore.TimelineEditor.Clips.GetAll())
            {
                bool want = ReferenceEquals(clip.Asset, asset);
                any |= want;
                if (want != (clip.SelectType != TCore.ClipSelectType.None))
                    changes.Add(new TCore.SelectClip(clip, want ? TCore.ClipSelectType.Full : TCore.ClipSelectType.None));
            }
            if (!any || changes.Count == 0)
                return;
            TCore.TimelineEditor.Gaps.Deselect();
            TCore.TimelineEditor.Cuts.Deselect();
            TCore.TimelineEditor.Clips.Select(changes);
        }
        catch (Exception)
        {
            // a selection that did not work is not worth a message: the clip is on the timeline
        }
    }
}
