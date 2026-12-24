namespace SparkyEdit.AssetPanel;

using Avalonia.Input;
using Avalonia.Platform.Storage;
using SparkyEdit.Features;
using SparkyEdit.EffectsPanel;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// Dropping files (or folders) from Explorer onto the panel imports them. Dragging a ready asset card out of the panel
/// onto the timeline places it there (the timeline is the drop target, see <see cref="AssetDrag"/>).
/// Kept in its own file: it is the only place that touches Avalonia's drag-and-drop API.
/// </summary>
public sealed partial class AssetPanelControl
{
    private void SetupFileDrop()
    {
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private static void OnDragOver(object? sender, DragEventArgs e)
    {
        // An asset card dragged from this panel is not a file import: it only means something over the timeline
        e.DragEffects = AssetDrag.Current != null || TransitionDrag.Current != null || EffectDrag.Current != null || SparkyEdit.TrackPanel.TrackDrag.Current != null || SparkyEdit.RotoPanel.RotoDrag.Current != null || SparkyEdit.TextEffectsPanel.TextEffectDrag.Current != null || SparkyEdit.ParticlePanel.ParticleDrag.Current != null || SparkyEdit.WebImagesPanel.WebImageDrag.Current != null || LinkedFileDrag.CurrentPath != null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnCardDragStarted(AssetCard card, PointerPressedEventArgs e)
    {
        _pendingSelectOnly = null; // dragging keeps the whole selection

        if (!card.IsUsable)
        {
            Notify(NotificationType.Information, "Add to timeline", "Wait until the asset has been read.");
            return;
        }

        if (!card.IsSelected)
            SelectOnly(card);

        // A track card does not place a clip: dropped on a clip of the timeline it makes that clip follow the track (same drag as the cards of the Track panel)
        if (card.Asset is TrackItemAsset trackItem)
        {
            await DragTrackAsync(card, trackItem.Track, e);
            return;
        }

        // A caption card (an SRT) is opened in the caption editor, not dragged onto the timeline
        if (card.Asset is CaptionItemAsset or DepthItemAsset)
            return;

        // A roto card does not place a clip either: dropped on a clip of the SAME video it cuts that clip out
        if (card.Asset is RotoItemAsset rotoItem)
        {
            await DragRotoAsync(card, rotoItem.Roto, e);
            return;
        }

        // The whole selection travels with the card (ready assets only, in panel order)
        var assets = SelectedAssets;
        if (assets.Count == 0)
            return;

        AssetDrag.Begin(assets);
        try
        {
            await DragDrop.DoDragDropAsync(e, AssetDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Drag to timeline", ex.Message);
        }
        finally
        {
            AssetDrag.End();
            card.ClearHover();
            // The OS drag swallowed the mouse-up: tell the input dispatcher the button is no longer held
            InputDispatcher.Instance.EndExternalDrag();
        }
    }

    /// <summary>Dragging a folder card (with the rest of the selection) to the timeline places everything ready inside it.</summary>
    private async void OnFolderDragStarted(FolderCard tile, PointerPressedEventArgs e)
    {
        _pendingFolderSelectOnly = null; // dragging keeps the whole selection
        if (!tile.IsSelected)
            SelectOnlyFolder(tile.Path);

        var assets = SelectedAssets;
        if (assets.Count == 0)
        {
            Notify(NotificationType.Information, "Add to timeline", "There is nothing ready to place in this folder.");
            return;
        }

        _folderDragActive = true;
        AssetDrag.Begin(assets);
        try
        {
            await DragDrop.DoDragDropAsync(e, AssetDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Drag to timeline", ex.Message);
        }
        finally
        {
            AssetDrag.End();
            _folderDragActive = false;
            tile.ClearHover();
            InputDispatcher.Instance.EndExternalDrag();
        }
    }

    private static async System.Threading.Tasks.Task DragTrackAsync(AssetCard card, SparkyEdit.Tracking.TrackAsset track, PointerPressedEventArgs e)
    {
        AssetPanelContext.Instance.TooltipsSuppressed = true;
        SparkyEdit.TrackPanel.TrackDrag.Begin(track);
        try
        {
            await DragDrop.DoDragDropAsync(e, SparkyEdit.TrackPanel.TrackDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Drag track", ex.Message);
        }
        finally
        {
            SparkyEdit.TrackPanel.TrackDrag.End();
            card.ClearHover();
            // The OS drag swallowed the mouse-up: tell the input dispatcher the button is no longer held
            InputDispatcher.Instance.EndExternalDrag();
        }
    }

    private static async System.Threading.Tasks.Task DragRotoAsync(AssetCard card, SparkyEdit.RotoPanel.RotoAsset roto, PointerPressedEventArgs e)
    {
        AssetPanelContext.Instance.TooltipsSuppressed = true;
        SparkyEdit.RotoPanel.RotoDrag.Begin(roto);
        try
        {
            await DragDrop.DoDragDropAsync(e, SparkyEdit.RotoPanel.RotoDrag.CreateTransfer(), DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            Notify(NotificationType.Error, "Drag roto effect", ex.Message);
        }
        finally
        {
            SparkyEdit.RotoPanel.RotoDrag.End();
            card.ClearHover();
            InputDispatcher.Instance.EndExternalDrag();
        }
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (AssetDrag.Current != null || TransitionDrag.Current != null || EffectDrag.Current != null || SparkyEdit.TrackPanel.TrackDrag.Current != null || SparkyEdit.RotoPanel.RotoDrag.Current != null || SparkyEdit.TextEffectsPanel.TextEffectDrag.Current != null || SparkyEdit.ParticlePanel.ParticleDrag.Current != null || SparkyEdit.WebImagesPanel.WebImageDrag.Current != null || LinkedFileDrag.CurrentPath != null)
            return; // our own asset / transition / effect drag, not files from Explorer

        var items = e.DataTransfer.TryGetFiles();
        if (items == null)
            return;

        var files = new List<string>();
        var roots = new List<string>();
        foreach (var item in items)
        {
            var local = item.TryGetLocalPath();
            if (string.IsNullOrEmpty(local))
                continue;

            if (Directory.Exists(local))
                roots.Add(local); // a dropped folder is counted and confirmed before anything is imported
            else
                files.Add(local);
        }

        if (files.Count == 0 && roots.Count == 0)
            return;

        if (_libraryMode)
        {
            if (roots.Count > 0)
            {
                string? firstLinked = null;
                foreach (string root in roots)
                {
                    string norm = LinkedFoldersStore.Normalize(root);
                    if (norm.Length == 0 || !Directory.Exists(norm))
                        continue;
                    LinkedFoldersStore.Add(norm);
                    firstLinked ??= norm;
                }
                if (firstLinked != null)
                    OpenLinkedFolder(firstLinked, firstLinked);
            }
            else
            {
                Notify(NotificationType.Information, "Library", "Drop a folder here to link it to the Library, or switch to Project Assets to import individual files.");
            }
            return;
        }

        await ImportDroppedAsync(files, roots);
    }
}
