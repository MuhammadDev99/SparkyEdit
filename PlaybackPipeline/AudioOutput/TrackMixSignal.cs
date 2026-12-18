namespace SparkyEdit.PlaybackPipeline.AudioOutput;

using System;

/// <summary>
/// Raised (UI thread) when a track's gain, pan, mute or solo was changed by the Audio Mixer panel. Those edits go straight to the <c>Track</c>, not through
/// <c>TimelineEditor.Track(...)</c>, so no <c>StateChange</c> is published and nobody would rebuild the audio plan. Handlers only mark their plan as outdated
/// (like <c>SceneListener.Changed</c>); the pictures are not affected, so this is NOT a media or edit-version change.
/// </summary>
internal static class TrackMixSignal
{
    public static event Action? Changed;

    public static void Raise() => Changed?.Invoke();
}
