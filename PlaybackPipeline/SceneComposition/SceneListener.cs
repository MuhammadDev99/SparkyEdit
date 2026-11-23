namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Numerics;
using System.Threading;

/// <summary>
/// Where the 3D audio listener (the "ears" of the 3D speakers) stands.
/// <para>
/// Normally the listener is the camera of the timeline (the camera clip at each moment, or the default camera). With
/// Scene Settings > Audio > "Listener follows the Scene Viewer camera" on, it is the Scene Viewer's navigation camera instead, so you can fly through the room and hear it
/// from where you are. The Scene Viewer publishes its camera here every frame (<see cref="Publish"/>); <see cref="SpatialPlanner"/> reads it when it builds a plan.
/// </para>
/// <para>
/// The viewer camera is not on the timeline, so it does not animate: the listener stands still at the viewer's position for the whole clip.
/// Exports never use it (see <see cref="UseTimelineCamera"/>): the file always has what the timeline's camera hears.
/// </para>
/// </summary>
internal static class SceneListener
{
    /// <summary>The viewer camera's eye in world units and its right vector (unit).</summary>
    private sealed record Pose(Vector3 Eye, Vector3 Right);

    private const int QuietMs = 300; // the audio plan is rebuilt this long after the viewer camera stopped moving, not on every mouse move
    private static Pose? _pose;
    private static int _timelineOnly;
    private static Timer? _timer;
    private static readonly object TimerLock = new();

    /// <summary>
    /// Raised (on a worker thread, after the viewer camera was still for a moment, or right after the option was switched) when the listener moved while it follows the viewer,
    /// or when it started / stopped following it. Handlers only mark the audio plan as outdated.
    /// </summary>
    public static event Action? Changed;

    /// <summary>
    /// The listener of an audio plan being built: true (with the viewer camera's eye in WORLD units and its right vector) when the option is on, the Scene Viewer is open
    /// and no export is building a plan. False: use the timeline's camera.
    /// </summary>
    public static bool TryGet(out Vector3 eye, out Vector3 right)
    {
        Pose? pose = Volatile.Read(ref _pose);
        if (pose == null || !SceneSettings.ListenerFollowsViewer || Volatile.Read(ref _timelineOnly) > 0)
        {
            eye = default;
            right = Vector3.UnitX;
            return false;
        }
        eye = pose.Eye;
        right = pose.Right;
        return true;
    }

    /// <summary>UI thread, every frame of the Scene Viewer. Cheap when nothing moved.</summary>
    public static void Publish(Vector3 eye, Vector3 right)
    {
        Pose? old = Volatile.Read(ref _pose);
        if (old != null && Vector3.DistanceSquared(old.Eye, eye) < 1e-8f && Vector3.DistanceSquared(old.Right, right) < 1e-8f)
            return;
        Volatile.Write(ref _pose, new Pose(eye, right));
        if (SceneSettings.ListenerFollowsViewer)
            Schedule();
    }

    /// <summary>The Scene Viewer closed: there is no navigation camera to listen from any more.</summary>
    public static void Clear()
    {
        if (Interlocked.Exchange(ref _pose, null) != null && SceneSettings.ListenerFollowsViewer)
            Schedule();
    }

    /// <summary>The option was switched.</summary>
    internal static void OptionChanged() => Schedule();

    /// <summary>While the returned scope is open <see cref="TryGet"/> says no: an export (or any plan that is saved to a file) is built with the timeline's camera. UI thread, like the plan builder.</summary>
    public static IDisposable UseTimelineCamera()
    {
        Interlocked.Increment(ref _timelineOnly);
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
                Interlocked.Decrement(ref _timelineOnly);
        }
    }

    private static void Schedule()
    {
        lock (TimerLock)
        {
            _timer ??= new Timer(_ => Changed?.Invoke(), null, Timeout.Infinite, Timeout.Infinite);
            _timer.Change(QuietMs, Timeout.Infinite);
        }
    }
}
