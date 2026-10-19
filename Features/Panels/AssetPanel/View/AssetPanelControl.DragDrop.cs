namespace SparkyEdit.AssetPanel;

using Avalonia.Input;
using Avalonia.Platform.Storage;
using SparkyEdit.Features;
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
        e.DragEffects = AssetDrag.Current != null ? DragDropEffects.None : DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnCardDragStarted(AssetCard card, PointerPressedEventArgs e)
    {
        _pendingSelectOnly = null; // dragging keeps the whole selection

        if (!card.IsReady)
        {
            Notify(NotificationType.Information, "Add to timeline", "Wait until the asset has finished processing.");
            return;
        }

        if (!card.IsSelected)
            SelectOnly(card);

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

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        if (AssetDrag.Current != null)
            return; // our own asset drag, not files from Explorer

        var items = e.DataTransfer.TryGetFiles();
        if (items == null)
            return;

        var paths = new List<string>();
        foreach (var item in items)
        {
            var local = item.TryGetLocalPath();
            if (string.IsNullOrEmpty(local))
                continue;

            if (Directory.Exists(local))
            {
                // A dropped folder brings every supported file inside it
                try
                {
                    paths.AddRange(Directory
                        .EnumerateFiles(local, "*", SearchOption.AllDirectories)
                        .Where(f => Core.IsSupported(f) && !f.EndsWith(ModelImporter.ZipExtension, StringComparison.OrdinalIgnoreCase)));   // zips inside a folder are not auto-imported as models
                }
                catch (Exception ex)
                {
                    Notify(NotificationType.Warning, "Import", $"Could not read folder: {ex.Message}");
                }
            }
            else
            {
                paths.Add(local);
            }
        }

        if (paths.Count > 0)
            await ImportAsync(paths);
    }
}
