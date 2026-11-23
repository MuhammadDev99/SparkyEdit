namespace SparkyEdit.ScriptPanel.Api;

using Avalonia.Threading;
using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Scripts run on a background thread; the editor model (TimelineEditor, the asset pool, ChangeTracker) must only be touched on the UI thread.
/// Every API call goes through here: it checks for Stop, hops to the UI thread, runs the work and hands the result (or the exception) back.
/// </summary>
internal static class Ui
{
    // Per run, not global: a script that was abandoned (stuck in a loop) keeps ITS cancelled token even when a newer run has started,
    // so it can never keep editing the project under the new run's token.
    private static readonly AsyncLocal<CancellationToken> s_cancel = new();

    /// <summary>Set by <see cref="SparkyEdit.ScriptPanel.ScriptHost"/> at the start of the script's own thread; flows into everything the script starts.</summary>
    public static CancellationToken Cancel
    {
        get => s_cancel.Value;
        set => s_cancel.Value = value;
    }

    public static T Run<T>(Func<T> work)
    {
        Cancel.ThrowIfCancellationRequested();
        if (Dispatcher.UIThread.CheckAccess())
            return work();

        T result = default!;
        Exception? error = null;
        Dispatcher.UIThread.Invoke(() =>
        {
            try
            {
                result = work();
            }
            catch (Exception ex)
            {
                error = ex;
            }
        });

        if (error != null)
            ExceptionDispatchInfo.Capture(error).Throw();
        return result;
    }

    public static void Run(Action work) =>
        Run<object?>(() =>
        {
            work();
            return null;
        });

    /// <summary>Runs an async editor operation (the media import) on the UI thread and waits for it from the script thread.</summary>
    public static T Await<T>(Func<Task<T>> work)
    {
        Cancel.ThrowIfCancellationRequested();
        if (Dispatcher.UIThread.CheckAccess())
            throw new InvalidOperationException("This call waits for the editor and cannot be made from the UI thread.");
        return Dispatcher.UIThread.InvokeAsync(work).GetAwaiter().GetResult();
    }
}
