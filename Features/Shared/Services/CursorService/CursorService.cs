namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using System;
using Cursor = SparkyEdit.Features.Cursors.Cursor;

/// <summary>
/// App-wide cursor service, shared by every panel and feature.
///
/// Anyone who needs to change the mouse cursor (hover over a handle, a drag in progress, a busy state...) asks this
/// service instead of touching <see cref="TopLevel.Cursor"/> directly. The service keeps the requested cursor applied
/// across the whole window, even while the pointer crosses child controls that would otherwise reset it.
///
/// Usage:
///   CursorService.Instance.Set(StandardCursors.Hand);   // show a cursor until it is cleared
///   CursorService.Instance.Clear();                      // back to the default cursor
///   using (CursorService.Instance.Use(StandardCursors.Wait)) { ... }   // cleared automatically at the end of the block
///
/// Panel-specific cursors (e.g. the timeline trim cursors) live next to their panel, not here.
/// </summary>
public class CursorService : ISingleton<CursorService>
{
    public static CursorService Instance { get; } = new();

    private Cursor? _currentCursor;
    private TopLevel? _activeTopLevel;

    public Cursor? Current => _currentCursor;
    public bool HasCustomCursor => _currentCursor != null;

    /// <summary>
    /// Display scaling of the window the cursor is shown on (1.0 = 100%). Bitmap cursors are made in device pixels,
    /// so <see cref="CursorRenderer"/> uses this to draw them at the right size.
    /// </summary>
    public double RenderScaling => GetActiveTopLevel()?.RenderScaling ?? 1.0;

    public event Action<Cursor?>? CursorChanged;

    private CursorService()
    {
        // Enforces cursor override across the window even when crossing child controls
        InputElement.PointerMovedEvent.AddClassHandler<TopLevel>(
            HandlePointerMoved,
            RoutingStrategies.Tunnel | RoutingStrategies.Bubble,
            handledEventsToo: true
        );
    }

    public void Set(Cursor cursor)
    {
        ArgumentNullException.ThrowIfNull(cursor);

        _currentCursor = cursor;
        ApplyToActive(cursor);
        CursorChanged?.Invoke(cursor);
    }

    public void Clear()
    {
        if (_currentCursor == null) return;

        _currentCursor = null;
        ApplyToActive(null);
        CursorChanged?.Invoke(null);
    }

    /// <summary>
    /// Scoped RAII helper: Automatically clears the cursor upon disposing.
    /// </summary>
    public IDisposable Use(Cursor cursor)
    {
        Set(cursor);
        return new CursorScope(this);
    }

    private void HandlePointerMoved(TopLevel topLevel, PointerEventArgs e)
    {
        _activeTopLevel = topLevel;

        if (_currentCursor != null && !ReferenceEquals(topLevel.Cursor, _currentCursor))
        {
            ApplyToTopLevel(topLevel, _currentCursor);
        }
    }

    private void ApplyToActive(Cursor? cursor)
    {
        var topLevel = GetActiveTopLevel();
        if (topLevel != null)
        {
            ApplyToTopLevel(topLevel, cursor);
        }
    }

    private static void ApplyToTopLevel(TopLevel topLevel, Cursor? cursor)
    {
        topLevel.Cursor = cursor != null ? cursor.AvaloniaCursor : Avalonia.Input.Cursor.Default;
    }

    private TopLevel? GetActiveTopLevel()
    {
        if (_activeTopLevel != null)
        {
            return _activeTopLevel;
        }

        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            return desktop.MainWindow;
        }

        return null;
    }

    private sealed class CursorScope(CursorService service) : IDisposable
    {
        public void Dispose() => service.Clear();
    }
}