namespace SparkyEdit.EffectControlsPanel;

using SparkyEdit.Features;
using System;
using System.Collections.Generic;

/// <summary>The tool panels of the top bar (Assets, Effects, Transitions, ...). Each one is a dock panel of its own; see <see cref="ToolPanels"/> for the id and title of each.</summary>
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
    SlowMo,
    CustomElements,
    Materials,
    WebImages,
}

/// <summary>
/// The tool panels of the top bar: Assets, Effects, Effect Controls, Transitions, Transition Controls, Text Style, Particles, Script, Record, Track, Roto,
/// Text to Speech, Transcribe, Image Gen, Fonts, Trim Silence, Depth Generation and Vocal Isolator (the Transitions panel also holds the text animations, behind its Visual / Text / Audio switch).
/// <para>
/// Every tool is a dock panel of its own (<see cref="DockPanelDescriptor"/>, group <see cref="DockPresets.ToolsGroup"/>): the top bar icon toggles it open / closed
/// (<see cref="DockWorkspaceManager.TogglePanel"/>) and any number of them can be open at the same time. This table is the one place that maps a <see cref="LeftPanelTab"/> to the
/// dock panel id (it is saved in the workspace layout, so never change an id without a migration) and to the title on the panel's header.
/// </para>
/// </summary>
internal static class ToolPanels
{
    internal readonly record struct Info(LeftPanelTab Tab, string Id, string Title);

    /// <summary>Every tool panel, in the order of the top bar.</summary>
    public static IReadOnlyList<Info> All { get; } =
    [
        new(LeftPanelTab.Assets, DockPresets.AssetsId, "Assets"),
        new(LeftPanelTab.WebImages, "web_images", "Web Images"),
        new(LeftPanelTab.Record, "record", "Record"),
        new(LeftPanelTab.Script, "script", "Script"),
        new(LeftPanelTab.EffectsLibrary, "effects_library", "Effects"),
        new(LeftPanelTab.Effects, "effect_controls", "Effect Controls"),
        new(LeftPanelTab.Transitions, "transitions", "Transitions"),
        new(LeftPanelTab.TransitionControls, "transition_controls", "Transition Controls"),
        new(LeftPanelTab.TextStyle, "text_style", "Text Style"),
        new(LeftPanelTab.Fonts, "fonts", "Fonts"),
        new(LeftPanelTab.Tts, "tts", "Text to Speech"),
        new(LeftPanelTab.Transcribe, "transcribe", "Captions"),
        new(LeftPanelTab.Silence, "silence", "Trim Silence"),
        new(LeftPanelTab.VocalIsolator, "vocal_isolator", "Vocal Isolator"),
        new(LeftPanelTab.Track, "track", "Track"),
        new(LeftPanelTab.Roto, "roto", "Rotoscoping"),
        new(LeftPanelTab.Particles, "particles", "Particles"),
        new(LeftPanelTab.CustomElements, "custom_elements", "Custom Elements"),
        new(LeftPanelTab.Materials, "materials", "Materials"),
        new(LeftPanelTab.ImageGen, "image_gen", "Image Gen"),
        new(LeftPanelTab.DepthGen, "depth_gen", "Depth Generation"),
        new(LeftPanelTab.SlowMo, "slow_mo", "AI Slow-Mo"),
    ];

    /// <summary>The title of a tool panel.</summary>
    public static string TitleOf(LeftPanelTab tab)
    {
        foreach (Info info in All)
        {
            if (info.Tab == tab)
                return info.Title;
        }
        throw new ArgumentOutOfRangeException(nameof(tab), tab, "Not a tool panel.");
    }

    /// <summary>The dock panel id of a tool panel.</summary>
    public static string IdOf(LeftPanelTab tab)
    {
        foreach (Info info in All)
        {
            if (info.Tab == tab)
                return info.Id;
        }
        throw new ArgumentOutOfRangeException(nameof(tab), tab, "Not a tool panel.");
    }
}
