namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.AssetPanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionControlsPanel;
using SparkyEdit.TransitionsPanel;
using System;
using System.Linq;
using TlTransition = global::SparkyEdit.TimelinePanel.Core.Transition;

/// <summary>A transition on the timeline: "Between" two touching clips, or a "Head" (start of a clip) / "Tail" (end of a clip).</summary>
public sealed class TransitionHandle
{
    internal TransitionHandle(TlTransition transition) => Transition = transition;

    internal TlTransition Transition { get; }

    public int Id => Transition.Id;

    /// <summary>"Between", "Head" or "Tail".</summary>
    public string Type => Transition.Type.ToString();

    /// <summary>Name of the look ("Cross Dissolve", ...).</summary>
    public string Name => Ui.Run(() => Transition.Asset is TransitionAsset a ? TransitionLibrary.Resolve(a)?.Name ?? TransitionLibrary.IdOf(a) : Transition.Asset.Name);

    public int Track => Transition.Track?.Index ?? -1;

    public double Start => Ui.Run(() => Transition.Start / ApiUtil.Fps());

    public double End => Ui.Run(() => Transition.End / ApiUtil.Fps());

    public double Duration => Ui.Run(() => Transition.TotalDuration / ApiUtil.Fps());

    /// <summary>Sets a parameter of the transition's look (by name, e.g. "Softness", or by 0-based position). See <c>Sparky.Catalog()</c> for each transition's parameters.</summary>
    public TransitionHandle Set(string param, double value)
    {
        Ui.Run(() =>
        {
            TransitionDefinition def = TransitionSettingsMath.DefinitionOf(Transition) ?? throw new InvalidOperationException("This transition has no adjustable look.");
            string n = ApiUtil.Norm(param);
            int index = -1;
            for (int i = 0; i < def.Params.Count; i++)
            {
                if (ApiUtil.Norm(def.Params[i].Name) == n)
                    index = i;
            }
            if (index < 0 && int.TryParse(param, out int byIndex) && byIndex >= 0 && byIndex < def.Params.Count)
                index = byIndex;
            if (index < 0)
                throw new ArgumentException($"The '{def.Name}' transition has no parameter '{param}'. Parameters: {(def.Params.Count == 0 ? "(none)" : string.Join(", ", def.Params.Select(p => p.Name)))}.");

            TransitionSettings? next = TransitionSettingsMath.WithParam(def, Transition.Settings, index, value);
            TimelineEditor.Transitions.SetSettings([Transition], [next]);
        });
        return this;
    }

    public TransitionHandle SetSound(string? sound, double volume = TransitionSettings.DefaultSoundVolume)
    {
        Ui.Run(() =>
        {
            TransitionDefinition? def = TransitionSettingsMath.DefinitionOf(Transition);
            TransitionSettings? next = TransitionSettingsMath.WithSound(def, Transition.Settings, string.IsNullOrWhiteSpace(sound) ? null : sound.Trim());
            if (Math.Abs(volume - TransitionSettings.DefaultSoundVolume) > 0.01)
                next = TransitionSettingsMath.WithSoundVolume(def, next, volume);
            TimelineEditor.Transitions.SetSettings([Transition], [next]);
        });
        return this;
    }

    public override string ToString() => $"Transition #{Id} {Type} \"{Name}\" track {Track} {Start:0.###}s-{End:0.###}s";
}
