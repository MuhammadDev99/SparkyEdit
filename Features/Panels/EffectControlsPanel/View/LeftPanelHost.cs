namespace SparkyEdit.EffectControlsPanel;

using Avalonia.Controls;
using System;

/// <summary>The panels that can sit in the top-left cell. The order here is the order of the panels passed to <see cref="LeftPanelHost"/>.</summary>
public enum LeftPanelTab
{
    Assets,
    EffectsLibrary,
    Effects,
    Transitions,
    TransitionControls,
    TextStyle,
    Particles,
    Script,
    Record,
    Track,
    Roto,
    Tts,
    Transcribe,
    ImageGen,
    Fonts,
    Silence,
    DepthGen,
    VocalIsolator,
}

/// <summary>
/// The top-left cell as a small panel host: Assets, Effects, Effect Controls, Transitions, Transition Controls, Text Style, Particles, Script, Record, Track, Roto,
/// Text to Speech, Transcribe, Image Gen, Fonts, Trim Silence, Depth Generation and Vocal Isolator (the Transitions panel also holds the text animations, behind its Visual / Text / Audio switch). All controls live on;
/// switching only changes visibility, so the asset panel keeps scroll, selection and thumbnails. Switching is manual (selecting a clip does not steal the panel).
/// The host has no tab strip of its own: the icons that switch it live in the <c>TopBar</c> and call <see cref="ShowTab"/>.
/// Everything stays in the left column: the viewer is a native window that covers any Avalonia control drawn over it.
/// </summary>
public sealed class LeftPanelHost : Grid
{
    private readonly Control[] _panels;

    public LeftPanelHost(Control assets, Control effectsLibrary, EffectControlsPanelControl effects, Control transitions, Control transitionControls, Control textStyle, Control particles, Control script, Control record, Control track, Control roto, Control tts, Control transcribe, Control imageGen, Control fonts, Control silence, Control depthGen, Control vocalIsolator)
    {
        Current = this;

        // Same order as LeftPanelTab
        _panels = new Control[] { assets, effectsLibrary, effects, transitions, transitionControls, textStyle, particles, script, record, track, roto, tts, transcribe, imageGen, fonts, silence, depthGen, vocalIsolator };
        foreach (Control panel in _panels)
            Children.Add(panel);

        ShowTab(LeftPanelTab.Assets);
    }

    /// <summary>The tab host of the editor (set when it is made), so other code (the MCP server, a shortcut) can bring a tab to the front.</summary>
    public static LeftPanelHost? Current { get; private set; }

    /// <summary>The panel on screen.</summary>
    public LeftPanelTab ActiveTab { get; private set; }

    /// <summary>Raised after the panel on screen changed (the top bar follows it to mark the active icon).</summary>
    public event Action<LeftPanelTab>? TabChanged;

    /// <summary>Brings a panel to the front.</summary>
    public void ShowTab(LeftPanelTab tab)
    {
        for (int i = 0; i < _panels.Length; i++)
            _panels[i].IsVisible = i == (int)tab;

        global::SparkyEdit.AssetPanel.TextStyleTarget.Enabled = tab == LeftPanelTab.TextStyle; // a selected word stays marked only while this panel is on screen
        ActiveTab = tab;
        TabChanged?.Invoke(tab);
    }

    /// <summary>Switches to the Fonts tab.</summary>
    public void ShowFonts() => ShowTab(LeftPanelTab.Fonts);

    /// <summary>Switches to the Transcribe tab (an SRT card of the Assets panel opens its caption editor there).</summary>
    public void ShowTranscribe() => ShowTab(LeftPanelTab.Transcribe);
}
