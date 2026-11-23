namespace SparkyEdit.TransitionsPanel;

using System;
using System.Collections.Generic;
using System.Globalization;

/// <summary>
/// The sound effects a picture transition can play, and how a transition's choice is stored.
/// <para>
/// <b>Stored value</b> (<c>TransitionSettings.Sound</c>): <c>null</c> = None (silent: the DEFAULT, so a transition makes no sound until one is chosen), <see cref="Auto"/> = the sound
/// that suits the look (see <see cref="AutoFor"/>), <c>"asset:&lt;id&gt;"</c> = a short project <c>AudioAsset</c> (<see cref="AssetSound"/>), otherwise one of the ids below. The ids are saved
/// in project files: never rename one. An id this version does not know (a project from a newer one) plays as Auto. "none" (written by an earlier build) means the same as null.
/// </para>
/// <para>
/// The built-in sounds are not recordings: every one is synthesized (see <c>TransitionSfxSynth</c>), shaped to the transition's length and placed so its main
/// accent lands on the cut. Which look gets which sound by default is decided in ONE place, <see cref="AutoFor"/>.
/// </para>
/// </summary>
public static class TransitionSfx
{
    /// <summary>The old stored spelling of "no sound" (same as null).</summary>
    public const string None = "none";

    /// <summary>Stored value for "pick the sound that suits the look".</summary>
    public const string Auto = "auto";

    /// <summary>Prefix for a custom transition sound backed by a project <c>AudioAsset</c> (<c>"asset:&lt;id&gt;"</c>).</summary>
    public const string AssetPrefix = "asset:";

    /// <summary>Maximum duration (exclusive) in seconds for an <c>AudioAsset</c> to appear under "Choose from assets".</summary>
    public const double MaxAssetDurationSeconds = 30.0;

    /// <summary>Label of the last dropdown item that lets the user pick a short audio asset from the project.</summary>
    public const string ChooseFromAssetsName = "Choose from assets";

    /// <summary>The index the Transition Controls panel gives the Sound row (not a shader parameter: the row asks for <c>SetSound</c>, not <c>SetParam</c>).</summary>
    public const int RowIndex = 100;

    public const string RowName = "Sound effect";

    /// <summary>The index of the Volume row under the Sound row (also not a shader parameter: it asks for <c>SetSoundVolume</c>).</summary>
    public const int VolumeRowIndex = 101;

    public const string VolumeRowName = "Volume";

    /// <summary>The index of the "Stretch with transition length" checkbox (only shown for an audio-asset sound; not a shader parameter: it asks for <c>SetSoundStretch</c>).</summary>
    public const int StretchRowIndex = 102;

    public const string StretchRowName = "Stretch with transition length";

    /// <summary>The top of the Volume slider in percent (100 = the level the sound is generated at; the sounds have headroom for a little more).</summary>
    public const double MaxVolume = 150.0;

    private static readonly string[] Ids = ["whoosh", "swish", "riser", "impact", "glitch", "zap", "pop", "shimmer", "tapestop"];
    private static readonly string[] Names = ["Whoosh", "Swish", "Riser", "Impact", "Glitch", "Zap", "Pop", "Shimmer", "Tape stop"];

    /// <summary>The dropdown, in order: 0 = None (the default), 1 = Auto, the generated sounds, then Choose from assets.</summary>
    public static IReadOnlyList<string> Choices { get; } = ["None", "Auto (matches the transition)", .. Names, ChooseFromAssetsName];

    /// <summary>The dropdown index of <see cref="ChooseFromAssetsName"/>.</summary>
    public static int ChooseFromAssetsChoice => Choices.Count - 1;

    /// <summary>The ids of the sounds (without Auto / None).</summary>
    public static IReadOnlyList<string> All => Ids;

    /// <summary>True for an id of a sound this version can make.</summary>
    public static bool IsKnown(string? id) => id != null && Array.IndexOf(Ids, id) >= 0;

    /// <summary>Formats the stored <c>TransitionSettings.Sound</c> value for an <c>AudioAsset</c> id.</summary>
    public static string AssetSound(int assetId) => AssetPrefix + assetId.ToString(CultureInfo.InvariantCulture);

    /// <summary>Parses a stored <c>"asset:&lt;id&gt;"</c> transition sound into its positive asset id.</summary>
    public static bool TryParseAssetId(string? sound, out int assetId)
    {
        if (sound != null
            && sound.StartsWith(AssetPrefix, StringComparison.Ordinal)
            && int.TryParse(sound.AsSpan(AssetPrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out assetId)
            && assetId > 0)
        {
            return true;
        }

        assetId = 0;
        return false;
    }

    /// <summary>True when <paramref name="sound"/> points to a project audio asset (<c>"asset:&lt;id&gt;"</c>).</summary>
    public static bool IsAssetSound(string? sound) => TryParseAssetId(sound, out _);

    /// <summary>True when an audio asset's duration is strictly between 0 and <see cref="MaxAssetDurationSeconds"/>.</summary>
    public static bool IsEligibleAssetDuration(TimeSpan duration) => duration > TimeSpan.Zero && duration.TotalSeconds < MaxAssetDurationSeconds;

    /// <summary>The dropdown entry of a stored value (an unknown id shows as Auto, which is how it plays).</summary>
    public static int ChoiceOf(string? sound)
    {
        if (sound == null || sound == None)
            return 0;
        if (sound == Auto)
            return 1;
        if (IsAssetSound(sound))
            return ChooseFromAssetsChoice;
        int i = Array.IndexOf(Ids, sound);
        return i >= 0 ? i + 2 : 1;
    }

    /// <summary>The stored value of a dropdown entry (None is null, the default; Choose from assets has no value of its own until an asset is picked).</summary>
    public static string? SoundOfChoice(int choice)
    {
        if (choice <= 0)
            return null;
        if (choice == 1)
            return Auto;
        int i = choice - 2;
        return i < Ids.Length ? Ids[i] : null;
    }

    /// <summary>The synthesized sound that is played for a transition: its stored choice, Auto resolved against the look. Null = silent or backed by an audio asset.</summary>
    /// <param name="sound">The stored value (<c>Settings.Sound</c>).</param>
    /// <param name="lookId">The id of the transition's look (a text preset starts with <see cref="TransitionLibrary.TextIdPrefix"/>).</param>
    /// <param name="category">The look's category, when it is known.</param>
    public static string? Effective(string? sound, string lookId, string? category)
    {
        if (sound == null || sound == None || IsAssetSound(sound))
            return null;
        return IsKnown(sound) ? sound : AutoFor(lookId, category);
    }

    /// <summary>
    /// The default sound of a look. The single place to change if a look should sound different: the look's id first, then its category (so a look somebody
    /// adds as a .sptrans file still gets something that fits), then a plain whoosh.
    /// </summary>
    public static string AutoFor(string lookId, string? category)
    {
        if (lookId.StartsWith(TransitionLibrary.TextIdPrefix, StringComparison.Ordinal))
            return "swish"; // a text animation: a light swish, not a scene change

        switch (lookId)
        {
            case "crossdissolve":
            case "slide":
            case "spin":
                return "whoosh";
            case "whippan":
            case "wipe":
            case "barndoors":
            case "radialwipe":
                return "swish";
            case "zoom":
                return "riser";
            case "diptoblack":
                return "tapestop";
            case "diptowhite":
                return "shimmer";
            case "pixeldissolve":
            case "iris":
                return "pop";
            case "pixelate":
            case "glitch":
                return "glitch";
        }

        return category?.ToLowerInvariant() switch
        {
            "wipe" => "swish",
            "dissolve" => "shimmer",
            "distort" => "glitch",
            _ => "whoosh",
        };
    }
}
