namespace SparkyEdit.PlaybackPipeline.GpuRendering;

using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Threading;

/// <summary>
/// THE render thread. It is the only thread that ever calls into the GPU renderer (SceneRenderer.dll: swap chains, the immediate context, Diligent) and into the
/// decoder's borrowed textures while they are being drawn. It replaces the old shared render lock (VideoSurface._renderLock) and DiligentRenderer.GpuGate: nothing
/// is locked any more, the work is handed to this thread instead, so two viewers can no longer wait for each other's frames or throw a built frame away.
///
/// Two ways in:
///   <see cref="Invoke(Action)"/>  runs the work on the render thread and waits for it (decoding + drawing a camera frame, a resize, a read back). Runs inline when
///                                 already on the render thread, so renderer methods can call each other freely.
///   <see cref="Post"/>            runs it later and does not wait (the UI thread uses it, so input never blocks on the GPU).
/// Work from the UI thread / the Scene Viewer goes into the urgent queue; the camera viewer's worker and presenter use the normal queue. The loop alternates between
/// the two when both have work, so a long decode cannot starve the Scene Viewer and the Scene Viewer cannot starve the playback presenter.
/// </summary>
public static class RenderThread
{
    private sealed class Job
    {
        public Action Run = null!;
        public bool Urgent;
        public ManualResetEventSlim? Done;     // set for Invoke: the caller waits on it
        public ExceptionDispatchInfo? Failure;
    }

    private static readonly ConcurrentQueue<Job> s_urgent = new();
    private static readonly ConcurrentQueue<Job> s_normal = new();
    private static readonly SemaphoreSlim s_wake = new(0);
    private static readonly Thread s_thread;
    private static bool s_lastWasUrgent;

    static RenderThread()
    {
        s_thread = new Thread(Loop)
        {
            IsBackground = true,
            Name = "SparkyEdit render",
            Priority = ThreadPriority.AboveNormal,
        };
        s_thread.Start();
    }

    /// <summary>True on the render thread itself.</summary>
    public static bool IsRenderThread => Thread.CurrentThread == s_thread;

    /// <summary>Throws when called from another thread: for methods that must never run anywhere else.</summary>
    [Conditional("DEBUG")]
    public static void AssertOwner()
    {
        if (!IsRenderThread)
            throw new InvalidOperationException("GPU work must run on the render thread (RenderThread.Invoke / Post).");
    }

    /// <summary>Runs <paramref name="action"/> on the render thread and waits until it has finished. An exception thrown by it is rethrown here.</summary>
    /// <param name="urgent">true (default): the Scene Viewer / UI queue; false: the camera viewer's worker and presenter queue.</param>
    public static void Invoke(Action action, bool urgent = true)
    {
        if (IsRenderThread)
        {
            action();
            return;
        }

        using ManualResetEventSlim done = new(false);
        Job job = new() { Run = action, Done = done, Urgent = urgent };
        Enqueue(job, urgent);
        done.Wait();
        job.Failure?.Throw();
    }

    /// <summary>Like <see cref="Invoke(Action)"/>, with a result.</summary>
    public static T Invoke<T>(Func<T> func, bool urgent = true)
    {
        T result = default!;
        // (a BLOCK lambda: "() => result = func()" is an expression with a value, so it would bind to this very overload again and recurse forever)
        Action run = () => { result = func(); };
        Invoke(run, urgent);
        return result;
    }

    /// <summary>Queues <paramref name="action"/> and returns at once. An exception is logged, never thrown into the thread that posted.</summary>
    public static void Post(Action action, bool urgent = true)
    {
        if (IsRenderThread)
        {
            RunGuarded(action);
            return;
        }
        Enqueue(new Job { Run = action, Urgent = urgent }, urgent);
    }

    private static void Enqueue(Job job, bool urgent)
    {
        (urgent ? s_urgent : s_normal).Enqueue(job);
        s_wake.Release();
    }

    private static void Loop()
    {
        while (true)
        {
            s_wake.Wait();
            Job? job = Next();
            if (job == null)
                continue;

            long started = Stopwatch.GetTimestamp();
            try
            {
                job.Run();
            }
            catch (Exception ex)
            {
                if (job.Done != null)
                    job.Failure = ExceptionDispatchInfo.Capture(ex);
                else
                    SparkyLogger.Log("A render thread job failed: " + ex, "Renderer");
            }
            finally
            {
                job.Done?.Set();
                Account(job.Urgent, started);
            }
        }
    }

    // How long the jobs of each queue ran, logged once a second when one of them was long: a long job is a frame that every other viewer waited behind
    private static long s_statFrom = Stopwatch.GetTimestamp();
    private static readonly double[] s_max = new double[2], s_sum = new double[2];
    private static readonly int[] s_count = new int[2];

    private static void Account(bool urgent, long started)
    {
        long now = Stopwatch.GetTimestamp();
        double ms = (now - started) * 1000.0 / Stopwatch.Frequency;
        int k = urgent ? 0 : 1;
        s_count[k]++;
        s_sum[k] += ms;
        if (ms > s_max[k])
            s_max[k] = ms;
        if ((now - s_statFrom) < Stopwatch.Frequency)
            return;
        if (s_max[0] > 8 || s_max[1] > 8)
            SparkyLogger.Log($"render thread, last second: UI/scene jobs {s_count[0]} (avg {s_sum[0] / Math.Max(1, s_count[0]):0.0} ms, longest {s_max[0]:0.0}); camera decode+draw jobs {s_count[1]} (avg {s_sum[1] / Math.Max(1, s_count[1]):0.0} ms, longest {s_max[1]:0.0})", "Renderer", "RenderThread");
        s_statFrom = now;
        s_max[0] = s_max[1] = s_sum[0] = s_sum[1] = 0;
        s_count[0] = s_count[1] = 0;
    }

    // Alternates between the two queues while both have work
    private static Job? Next()
    {
        Job? job;
        if (s_lastWasUrgent)
        {
            if (s_normal.TryDequeue(out job))
            {
                s_lastWasUrgent = false;
                return job;
            }
            if (s_urgent.TryDequeue(out job))
                return job;
        }
        else
        {
            if (s_urgent.TryDequeue(out job))
            {
                s_lastWasUrgent = true;
                return job;
            }
            if (s_normal.TryDequeue(out job))
                return job;
        }
        return null;
    }

    private static void RunGuarded(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            SparkyLogger.Log("A render thread job failed: " + ex, "Renderer");
        }
    }
}
