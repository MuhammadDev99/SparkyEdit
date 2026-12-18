namespace SparkyEdit;

using SparkyEdit.Features;
using System;

/// <summary>Application areas that can own keyboard focus / shortcuts.</summary>
public enum AppPanel
{
    None,
    Timeline,
    Assets,
    Effects,
    Viewport,
    SceneViewer,
    TransitionControls,
    Record,
    Track,
    Roto,
    Tts,
    Transcribe,
    ImageGen,
    Silence,
    DepthGen,
    VocalIsolator,
    SlowMo,
}

/// <summary>What was copied most recently (clips and markers have separate clipboards, but Ctrl+V is shared).</summary>
public enum ClipboardKind
{
    None,
    Clips,
    Markers,
}

/// <summary>
/// Application-wide UI context: which panel currently has focus and what the user copied last.
/// (Named SparkyContext because <c>AppContext</c> collides with <see cref="System.AppContext"/>.)
/// </summary>
public static class SparkyContext
{
    private static AppPanel _focusedPanel = AppPanel.None;

    /// <summary>The panel that last received a press. Shortcuts such as paste only apply while this is the target panel.</summary>
    public static AppPanel FocusedPanel
    {
        get => _focusedPanel;
        set
        {
            if (_focusedPanel == value) return;
            _focusedPanel = value;
            FocusedPanelChanged?.Invoke(value);
        }
    }

    /// <summary>Which clipboard (clips or markers) was filled last.</summary>
    public static ClipboardKind LastCopied { get; set; } = ClipboardKind.None;

    private static ProjectContext? _activeProject;

    /// <summary>
    /// The project that is open in the editor (set once a project was opened or created, see SaveService). Null while none
    /// was: the startup window, or an empty editor. Things that must not touch files a project is using check this.
    /// </summary>
    public static ProjectContext? ActiveProject
    {
        get => _activeProject;
        set
        {
            if (ReferenceEquals(_activeProject, value)) return;
            _activeProject = value;
            ActiveProjectChanged?.Invoke();
        }
    }

    public static event Action<AppPanel>? FocusedPanelChanged;

    /// <summary>Raised on the UI thread after <see cref="ActiveProject"/> changed.</summary>
    public static event Action? ActiveProjectChanged;
}
