namespace SparkyEdit.AssetPanel;

using System;

/// <summary>
/// The one place every script in the asset panel asks "what is the panel doing right now?": whether an asset drag to
/// the timeline is running and whether card tooltips may show. Same idea as <c>TimelineContext</c>: it only HOLDS the
/// values (global, one for the whole panel) and contains no behaviour. Whoever changes a value does the work that
/// belongs to the change (see <c>AssetDrag</c>), everyone else just reads it.
/// <see cref="Changed"/> fires after a value changed, so the panel can refresh the cards.
/// Not for content: the assets and the selection live in the core / the panel.
/// </summary>
public sealed class AssetPanelContext : ISingleton<AssetPanelContext>
{
    public static AssetPanelContext Instance { get; } = new();

    private AssetPanelContext() { }

    /// <summary>Raised after IsDraggingAssets or TooltipsSuppressed changed.</summary>
    public event Action? Changed;

    /// <summary>Raised after <see cref="SelectedAssetIds"/> changed (the timeline highlights the clips that use them).</summary>
    public event Action? SelectionChanged;

    private System.Collections.Generic.HashSet<int> _selectedAssetIds = new();

    /// <summary>Ids of the assets selected in the asset panel. Read by the timeline canvas to outline the clips that use them.</summary>
    public System.Collections.Generic.IReadOnlySet<int> SelectedAssetIds => _selectedAssetIds;

    /// <summary>Set by the asset panel whenever its selection changes.</summary>
    public void SetSelectedAssets(System.Collections.Generic.IEnumerable<int> ids)
    {
        var next = new System.Collections.Generic.HashSet<int>(ids);
        if (next.SetEquals(_selectedAssetIds))
            return;
        _selectedAssetIds = next;
        SelectionChanged?.Invoke();
    }

    private bool _showClipHighlight = true;

    /// <summary>
    /// Whether the timeline outlines the clips that use the assets selected in the panel. Toggled from the asset
    /// panel's options bar. Raises <see cref="SelectionChanged"/> so the timeline canvas redraws.
    /// </summary>
    public bool ShowClipHighlight
    {
        get => _showClipHighlight;
        set
        {
            if (_showClipHighlight == value)
                return;
            _showClipHighlight = value;
            SelectionChanged?.Invoke();
        }
    }

    private bool _isDraggingAssets;
    private bool _tooltipsSuppressed;

    /// <summary>An asset drag from the panel to the timeline is running (set by <c>AssetDrag.Begin</c> / <c>End</c>).</summary>
    public bool IsDraggingAssets
    {
        get => _isDraggingAssets;
        set
        {
            if (_isDraggingAssets == value)
                return;
            _isDraggingAssets = value;
            Changed?.Invoke();
        }
    }

    /// <summary>
    /// Card tooltips must not show. True from the start of an asset drag until the pointer really enters a card again:
    /// the timeline canvas is a native window that gives Avalonia no pointer events, so after a drag the card under
    /// the old position would still count as hovered and pop its tooltip up over the canvas.
    /// </summary>
    public bool TooltipsSuppressed
    {
        get => _tooltipsSuppressed;
        set
        {
            if (_tooltipsSuppressed == value)
                return;
            _tooltipsSuppressed = value;
            Changed?.Invoke();
        }
    }
}
