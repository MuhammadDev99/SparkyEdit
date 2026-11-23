namespace SparkyEdit.ParticlePanel;

using Avalonia.Input;
using SparkyEdit.AssetPanel;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

/// <summary>
/// A particle drag from the Particles panel to the timeline. Both ends live in this process, so the preset travels through <see cref="Current"/>; the OS drag only needs some payload
/// (a private app format other programs ignore). Same idea as <c>EffectDrag</c>, <c>TextEffectDrag</c> and <see cref="AssetDrag"/>.
/// <para>
/// Unlike an asset card, a particle card has no asset yet: the emitter asset is only made when the card is DROPPED (a drag that is cancelled leaves nothing behind in the asset panel).
/// While the pointer is over the timeline, <see cref="Ghost"/> stands in for it: a throw-away emitter asset that is never added to the project, so the timeline can draw the same translucent
/// preview clip it draws for an asset drag. The drop itself is done by the panel that started the drag (<see cref="DropAsync"/>).
/// </para>
/// </summary>
public static class ParticleDrag
{
    private static readonly DataFormat<string> PresetId = DataFormat.CreateStringApplicationFormat("sparkyedit-particle");

    private static Func<ParticlePreset, int?, int?, Task>? _place;
    private static IReadOnlyList<Asset>? _ghost;

    /// <summary>The preset being dragged, or null when no particle drag is running.</summary>
    public static ParticlePreset? Current { get; private set; }

    /// <summary>
    /// The stand-in for the dragged emitter while it is over the timeline (null when no particle drag is running). The same list instance for the whole drag,
    /// because the timeline tells "still the same drag" by reference. Never part of the project.
    /// </summary>
    public static IReadOnlyList<Asset>? Ghost => _ghost;

    /// <param name="preset">The card being dragged.</param>
    /// <param name="place">Puts the preset's particles on the timeline: preset, start frame, track (what the timeline worked out from the pointer).</param>
    public static void Begin(ParticlePreset preset, Func<ParticlePreset, int?, int?, Task> place)
    {
        Current = preset;
        _place = place;
        _ghost = [new ImageAsset { Name = preset.Name, ParticleJson = preset.Settings.ToJson() }];
    }

    /// <summary>Raised when the drag is over (dropped or cancelled), so the timeline can drop its preview.</summary>
    public static event Action? Ended;

    public static void End()
    {
        Current = null;
        _place = null;
        _ghost = null;
        Ended?.Invoke();
    }

    /// <summary>
    /// The card was dropped on the timeline at <paramref name="frame"/> / <paramref name="track"/>: make the emitter and put its clip there. Fire and forget for the timeline (the panel reports
    /// what happened in its own status line); it takes what it needs right here, because <see cref="End"/> runs as soon as the drag call returns.
    /// </summary>
    public static Task DropAsync(int frame, int track)
    {
        ParticlePreset? preset = Current;
        Func<ParticlePreset, int?, int?, Task>? place = _place;
        return preset == null || place == null ? Task.CompletedTask : place(preset, frame, track);
    }

    /// <summary>The payload handed to the OS drag. The only place that builds an outgoing particle data transfer.</summary>
    public static DataTransfer CreateTransfer()
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(PresetId, Current?.Id ?? string.Empty));
        return transfer;
    }
}
