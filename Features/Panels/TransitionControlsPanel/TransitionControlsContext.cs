namespace SparkyEdit.TransitionControlsPanel;

using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;

// TRANSITION CONTROLS PANEL: what the view shows, and what it may ask for.
//   ITransitionSettingsCommands  everything the panel asks the timeline side to do (one undo step each). The panel never touches a transition.
//   TransitionSettingsMath       the pure rules for one transition's settings (see its file).
//   TransitionModelBuilder       pure function (targets, playhead) -> TransitionPanelModel. No Avalonia, no engine calls.
//   MULTI-SELECTION: the selected transitions are edited together. Their SHARED look decides the parameter rows (different looks: no rows, only the
//   speed curve, which every transition has). A value the transitions disagree on shows as mixed; an edit sets it on all of them.

public enum TransitionPanelMode
{
    NoProject,
    NothingSelected,
    Ready,
}

/// <summary>One shader parameter of the shared look. <paramref name="Value"/> is the first target's; <paramref name="Mixed"/>: the targets disagree.</summary>
public sealed record TransitionParamRow(
    int Index,
    string Name,
    TransitionParamKind Kind,
    double Min,
    double Max,
    double Default,
    double Step,
    string Unit,
    IReadOnlyList<string>? Choices,
    double Value,
    bool Mixed,
    bool IsOverridden
);

public sealed record TransitionPanelModel(
    TransitionPanelMode Mode,
    string Title,
    string Subtitle,
    IReadOnlyList<TransitionParamRow> Params,
    SpeedCurve? Curve,
    bool CurveMixed,
    double? PlayheadU,
    bool HasChanges,
    TransitionParamRow? Sound = null,
    TransitionParamRow? SoundVolume = null,
    int? SoundAssetId = null,
    bool SoundAssetMixed = false,
    TransitionParamRow? SoundStretch = null
)
{
    public static TransitionPanelModel Empty(TransitionPanelMode mode) => new(mode, string.Empty, string.Empty, [], null, false, null, false);
}

/// <summary>Everything the panel asks the timeline side to do. Each call is one undo step; locked tracks are skipped by the engine.</summary>
public interface ITransitionSettingsCommands
{
    /// <summary>The selected transitions of the active timeline (empty when there is no timeline).</summary>
    IReadOnlyList<Transition> GetTargets();

    int PlayheadFrame { get; }

    void SetParam(IReadOnlyList<Transition> targets, int index, double value);
    void ResetParam(IReadOnlyList<Transition> targets, int index);
    void SetCurve(IReadOnlyList<Transition> targets, SpeedCurve? curve);

    /// <summary>The sound effect of the transitions: null = None (silent, the default), <see cref="TransitionSfx.Auto"/> = the sound that suits the look, otherwise a sound's id.</summary>
    void SetSound(IReadOnlyList<Transition> targets, string? sound);

    /// <summary>The level of the transitions' sound effect in percent (100 = as generated).</summary>
    void SetSoundVolume(IReadOnlyList<Transition> targets, double percent);

    /// <summary>Stretch (true) or not (false) the transitions' audio-asset sound to the length of the transition.</summary>
    void SetSoundStretch(IReadOnlyList<Transition> targets, bool stretch);

    /// <summary>Every parameter back at the look's default and constant speed.</summary>
    void ResetAll(IReadOnlyList<Transition> targets);
}

public static class TransitionModelBuilder
{
    public static TransitionPanelModel Build(IReadOnlyList<Transition> targets, int playheadFrame, bool hasProject)
    {
        if (!hasProject)
            return TransitionPanelModel.Empty(TransitionPanelMode.NoProject);
        if (targets.Count == 0)
            return TransitionPanelModel.Empty(TransitionPanelMode.NothingSelected);

        Transition first = targets[0];
        TransitionDefinition? firstDef = TransitionSettingsMath.DefinitionOf(first);

        // The shared look: the parameter rows exist only when every target is the same transition
        bool sameLook = true;
        string firstId = first.Asset is SparkyEdit.AssetPanel.TransitionAsset fa ? TransitionLibrary.IdOf(fa) : string.Empty;
        for (int i = 1; i < targets.Count && sameLook; i++)
            sameLook = targets[i].Asset is SparkyEdit.AssetPanel.TransitionAsset ta && TransitionLibrary.IdOf(ta) == firstId;

        var rows = new List<TransitionParamRow>();
        bool hasChanges = false;
        for (int i = 0; i < targets.Count; i++)
        {
            if (targets[i].Settings != null)
                hasChanges = true;
        }

        if (sameLook && firstDef != null)
        {
            TransitionSettings firstValues = TransitionSettingsMath.Effective(firstDef, first.Settings);
            for (int p = 0; p < firstDef.Params.Count && p < TransitionSettings.MaxPairParams; p++)
            {
                TransitionParam def = firstDef.Params[p];
                bool mixed = false;
                bool overridden = false;
                for (int i = 0; i < targets.Count; i++)
                {
                    float v = TransitionSettingsMath.Effective(firstDef, targets[i].Settings)[p];
                    if (v != firstValues[p])
                        mixed = true;
                    if (v != def.Default)
                        overridden = true;
                }
                rows.Add(new TransitionParamRow(p, def.Name, def.Kind, def.Min, def.Max, def.Default, def.Step, def.Unit, def.Choices, firstValues[p], mixed, overridden));
            }
        }

        SpeedCurve? curve = first.Settings?.Curve;
        bool curveMixed = false;
        for (int i = 1; i < targets.Count; i++)
        {
            if (!Equals(targets[i].Settings?.Curve, curve))
                curveMixed = true;
        }

        // The sound effect: every PICTURE transition can have one, whatever its look (an audio transition is itself a fade and has none)
        TransitionParamRow? soundRow = null;
        TransitionParamRow? volumeRow = null;
        TransitionParamRow? stretchRow = null;
        int? soundAssetId = null;
        bool soundAssetMixed = false;
        bool allPicture = true;
        for (int i = 0; i < targets.Count && allPicture; i++)
            allPicture = targets[i].Asset is SparkyEdit.AssetPanel.TransitionAsset pa && TransitionLibrary.AudioFor(pa) == null;
        if (allPicture)
        {
            int choice = TransitionSfx.ChoiceOf(first.Settings?.Sound);
            bool soundMixed = false;
            bool soundChosen = false;
            for (int i = 0; i < targets.Count; i++)
            {
                int c = TransitionSfx.ChoiceOf(targets[i].Settings?.Sound);
                if (c != choice)
                    soundMixed = true;
                if (c != 0)
                    soundChosen = true;
            }
            if (!soundMixed && choice == TransitionSfx.ChooseFromAssetsChoice && TransitionSfx.TryParseAssetId(first.Settings?.Sound, out int firstAssetId))
            {
                soundAssetId = firstAssetId;
                for (int i = 1; i < targets.Count; i++)
                {
                    if (!TransitionSfx.TryParseAssetId(targets[i].Settings?.Sound, out int otherId) || otherId != firstAssetId)
                    {
                        soundAssetMixed = true;
                        soundAssetId = null;
                        break;
                    }
                }
            }
            float volume = first.Settings?.SoundVolume ?? TransitionSettings.DefaultSoundVolume;
            bool volumeMixed = false;
            bool volumeChanged = false;
            for (int i = 0; i < targets.Count; i++)
            {
                float v = targets[i].Settings?.SoundVolume ?? TransitionSettings.DefaultSoundVolume;
                if (v != volume)
                    volumeMixed = true;
                if (v != TransitionSettings.DefaultSoundVolume)
                    volumeChanged = true;
            }
            volumeRow = new TransitionParamRow(TransitionSfx.VolumeRowIndex, TransitionSfx.VolumeRowName, TransitionParamKind.Slider, 0, TransitionSfx.MaxVolume, TransitionSettings.DefaultSoundVolume, 1, "%", null, volume, volumeMixed, volumeChanged);
            bool stretch = first.Settings?.SoundStretch ?? false;
            bool stretchMixed = false;
            bool stretchChanged = false;
            for (int i = 0; i < targets.Count; i++)
            {
                bool s = targets[i].Settings?.SoundStretch ?? false;
                if (s != stretch)
                    stretchMixed = true;
                if (s)
                    stretchChanged = true;
            }
            stretchRow = new TransitionParamRow(TransitionSfx.StretchRowIndex, TransitionSfx.StretchRowName, TransitionParamKind.Checkbox, 0, 1, 0, 1, string.Empty, null, stretch ? 1 : 0, stretchMixed, stretchChanged);
            soundRow = new TransitionParamRow(TransitionSfx.RowIndex, TransitionSfx.RowName, TransitionParamKind.Dropdown, 0, TransitionSfx.Choices.Count - 1, 0, 1, string.Empty, TransitionSfx.Choices, choice, soundMixed, soundChosen);
        }

        double? playheadU = null;
        if (first.TotalDuration > 0 && playheadFrame >= first.Start && playheadFrame < first.End)
            playheadU = (playheadFrame - first.Start) / (double)first.TotalDuration;

        string title = targets.Count > 1 ? targets.Count + " transitions" : firstDef?.Name ?? first.Asset?.Name ?? "Transition";
        string subtitle = targets.Count > 1
            ? (sameLook ? firstDef?.Name ?? string.Empty : "Different transitions: only the speed curve is shared")
            : firstDef != null && rows.Count == 0 ? "This transition has no parameters, only a speed curve" : string.Empty;

        return new TransitionPanelModel(TransitionPanelMode.Ready, title, subtitle, rows, curve, curveMixed, playheadU, hasChanges, soundRow, volumeRow, soundAssetId, soundAssetMixed, stretchRow);
    }
}
