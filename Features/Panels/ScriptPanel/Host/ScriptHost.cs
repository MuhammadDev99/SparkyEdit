namespace SparkyEdit.ScriptPanel;

using Avalonia.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Scripting;
using Microsoft.CodeAnalysis.Scripting;
using SparkyEdit.ScriptPanel.Api;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

/// <summary>What one script run did. <see cref="Error"/> is written for the AI: it names the line and says what to fix.</summary>
public sealed record ScriptRunResult(bool Success, bool Cancelled, string Output, string? Error, int? Line, bool ChangedProject);

/// <summary>
/// Compiles and runs a C# script (Roslyn) against the Sparky API.
///  - The script runs on its OWN thread; every API call hops to the UI thread (see Api/Ui.cs), so the editor stays responsive and Stop works.
///  - The whole run is ONE undo step: a ChangeTracker transaction is opened on the UI thread before the script starts and closed when it ends.
///  - A script that fails or is stopped is rolled back (undone) so a half-applied edit never stays.
///  - Compile errors and runtime errors come back with line numbers of the script, ready to be sent to the AI again.
/// Everything except the script thread itself must be called on the UI thread.
/// </summary>
public sealed class ScriptHost
{
    private const string ScriptFile = "script.csx";
    private static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(3);

    private static readonly ScriptOptions Options = ScriptOptions
        .Default.WithReferences(
            typeof(object).Assembly,
            typeof(Enumerable).Assembly,
            typeof(List<>).Assembly,
            typeof(HashSet<>).Assembly,
            Assembly.Load("System.Runtime"),
            typeof(SparkyApi).Assembly
        )
        .WithImports("System", "System.Linq", "System.Collections.Generic", "SparkyEdit.ScriptPanel.Api")
        .WithFilePath(ScriptFile)
        .WithEmitDebugInformation(true)
        .WithFileEncoding(Encoding.UTF8)
        .WithOptimizationLevel(OptimizationLevel.Release);

    private sealed class Run
    {
        public required string Label { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public required TaskCompletionSource<ScriptRunResult> Done { get; init; }
        public StringBuilder Output { get; } = new();
        public int Finished;
    }

    private Run? _current;
    private int _counter;
    private string? _lastLabel;

    /// <summary>One line of output from <c>Log(...)</c> (raised on the UI thread).</summary>
    public event Action<string>? OutputLine;

    /// <summary>Raised on the UI thread when a run starts or ends.</summary>
    public event Action? StateChanged;

    public bool IsRunning => _current != null;

    /// <summary>True while the newest undo step of the project is the last script run (so "Undo Run" would undo exactly that run).</summary>
    public bool CanUndoRun => _lastLabel != null && !IsRunning && History.Instance.UndoLabel == _lastLabel;

    /// <summary>Undoes the last script run, as long as nothing was edited after it.</summary>
    public bool UndoRun()
    {
        if (!CanUndoRun)
            return false;
        bool ok = History.Instance.Undo();
        StateChanged?.Invoke();
        return ok;
    }

    /// <summary>Text snapshot of the project for the AI (tracks, clips, effects, markers, assets). UI thread.</summary>
    public string DescribeProject() => Describer.Project();

    /// <summary>Text list of every effect, parameter, transition, text preset, shape and font. UI thread.</summary>
    public string DescribeCatalog() => Describer.Catalog();

    /// <summary>Asks the running script to stop. A script stuck in a loop that never calls the API is abandoned after a few seconds.</summary>
    public void Stop()
    {
        Run? run = _current;
        if (run == null)
            return;

        run.Cts.Cancel();
        DispatcherTimer.RunOnce(
            () =>
            {
                if (ReferenceEquals(_current, run))
                    Finish(run, new ScriptRunResult(false, true, run.Output.ToString(), "The script did not react to Stop and was abandoned.", null, false));
            },
            StopGrace
        );
    }

    /// <summary>Runs the script. Call on the UI thread; the task completes on the UI thread.</summary>
    public Task<ScriptRunResult> RunAsync(string code)
    {
        if (!Dispatcher.UIThread.CheckAccess())
            throw new InvalidOperationException("ScriptHost.RunAsync must be called on the UI thread.");
        if (IsRunning)
            throw new InvalidOperationException("A script is already running.");

        var run = new Run
        {
            Label = $"Script Run #{++_counter}",
            Cts = new CancellationTokenSource(),
            Done = new TaskCompletionSource<ScriptRunResult>(TaskCreationOptions.RunContinuationsAsynchronously),
        };
        _current = run;

        // ONE transaction for the whole run: the outermost scope owns the history label, every operation inside only joins it
        _ = ChangeTracker.Track(label: run.Label);
        StateChanged?.Invoke();

        CancellationToken token = run.Cts.Token;
        var thread = new Thread(() =>
        {
            ScriptRunResult result = Execute(code, run, token);
            Dispatcher.UIThread.Post(() => Finish(run, result));
        })
        {
            IsBackground = true,
            Name = "SparkyEdit script",
        };
        thread.Start();

        return run.Done.Task;
    }

    // ---------------------------------------------------------------- UI thread: close the run

    private void Finish(Run run, ScriptRunResult result)
    {
        if (Interlocked.Exchange(ref run.Finished, 1) != 0)
            return;

        try
        {
            // Close the transaction: this is where the undo step is made (nothing changed = no step)
            default(ChangeTracker.Scope).Dispose();

            bool changed = History.Instance.UndoLabel == run.Label;
            if (!result.Success && changed)
            {
                // A failed or stopped script leaves nothing behind
                History.Instance.Undo();
                changed = false;
            }

            if (result.Success && changed)
                _lastLabel = run.Label;

            result = result with { ChangedProject = changed, Output = run.Output.ToString() };
        }
        catch (Exception ex)
        {
            result = result with { Success = false, Error = (result.Error is { Length: > 0 } e ? e + "\n" : string.Empty) + "Closing the undo step failed: " + ex.Message };
        }
        finally
        {
            _current = null;
            run.Cts.Dispose();
        }

        StateChanged?.Invoke();
        run.Done.TrySetResult(result);
    }

    // ---------------------------------------------------------------- script thread

    private ScriptRunResult Execute(string code, Run run, CancellationToken token)
    {
        Ui.Cancel = token; // AsyncLocal: belongs to this run only

        void Out(string line)
        {
            lock (run.Output)
                run.Output.AppendLine(line);
            Dispatcher.UIThread.Post(() => OutputLine?.Invoke(line));
        }

        try
        {
            Script<object?> script = CSharpScript.Create<object?>(code, Options, typeof(ScriptGlobals));

            // 1. Compile: every error with its line
            var diagnostics = script.Compile(token);
            var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
            if (errors.Count > 0)
            {
                int? first = null;
                var sb = new StringBuilder("The script does not compile:\n");
                foreach (Diagnostic d in errors.Take(10))
                {
                    var pos = d.Location.GetLineSpan().StartLinePosition;
                    first ??= pos.Line + 1;
                    sb.AppendLine($"  line {pos.Line + 1}, col {pos.Character + 1}: {d.Id} {d.GetMessage()}");
                }
                if (errors.Count > 10)
                    sb.AppendLine($"  ... and {errors.Count - 10} more");
                return Fail(run, sb.ToString().TrimEnd(), first);
            }

            // 2. Guard rail: only the Sparky API, no files / processes / network / editor internals
            List<string> blocked = ScriptGuard.Check(script.GetCompilation());
            if (blocked.Count > 0)
                return Fail(run, "The script uses something scripts may not use:\n  " + string.Join("\n  ", blocked), null);

            // 3. Run
            var globals = new ScriptGlobals(new SparkyApi(Out, token));
            script.RunAsync(globals, token).GetAwaiter().GetResult();
            return new ScriptRunResult(true, false, string.Empty, null, null, false);
        }
        catch (Exception ex) when (IsCancel(ex, token))
        {
            return new ScriptRunResult(false, true, string.Empty, "The script was stopped.", null, false);
        }
        catch (Exception ex)
        {
            Exception inner = Unwrap(ex);
            int? line = LineOf(ex) ?? LineOf(inner);
            string kind = inner is ArgumentException or InvalidOperationException or NotSupportedException ? string.Empty : inner.GetType().Name + ": ";
            string where = line is int l ? $"line {l}: " : string.Empty;
            return Fail(run, $"The script failed at runtime, {where}{kind}{inner.Message}".Replace(", : ", ": "), line);
        }
    }

    private static ScriptRunResult Fail(Run run, string error, int? line) => new(false, false, string.Empty, error, line, false);

    private static bool IsCancel(Exception ex, CancellationToken token) =>
        ex is OperationCanceledException || (token.IsCancellationRequested && Unwrap(ex) is OperationCanceledException);

    private static Exception Unwrap(Exception ex)
    {
        while (true)
        {
            if (ex is AggregateException { InnerExceptions.Count: 1 } agg)
                ex = agg.InnerExceptions[0];
            else if (ex is TargetInvocationException { InnerException: { } tie })
                ex = tie;
            else
                return ex;
        }
    }

    private static readonly Regex LineRx = new(@"script\.csx:line (\d+)", RegexOptions.Compiled);

    /// <summary>The script line from the stack trace of a runtime error (the script is compiled with debug info and the file name script.csx).</summary>
    private static int? LineOf(Exception ex)
    {
        Match m = LineRx.Match(ex.StackTrace ?? string.Empty);
        return m.Success && int.TryParse(m.Groups[1].Value, out int line) ? line : null;
    }
}
