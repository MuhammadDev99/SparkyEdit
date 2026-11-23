namespace SparkyEdit.AiModels;

using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// One GPU-resident AI model. Every model lives in its own out-of-process Python worker whose checkpoint stays in VRAM
/// for as long as the process is alive, so "loaded" means "the worker is up" and "eject" means "the worker is gone".
/// </summary>
internal interface IAiModel
{
    /// <summary>Short name for logs and error messages.</summary>
    string Name { get; }

    /// <summary>Optional <see cref="AiPackageId"/> linking this worker to <see cref="AiInstallService"/>.</summary>
    string? PackageId => null;

    /// <summary>True when the Python environment and weights required by this model are present on disk.</summary>
    bool IsInstalled => true;

    /// <summary>True while the checkpoint is resident on the GPU and ready to serve a request.</summary>
    bool IsLoaded { get; }

    /// <summary>
    /// True while the model is in the middle of a job. A busy model is never ejected to make room for another one
    /// (that would cut its work short, or make it reload straight away and take the GPU back), and its Eject button stays off.
    /// </summary>
    bool IsBusy { get; }

    /// <summary>Starts the model and blocks until it is ready (this can take a minute). Returns false, with a message, when it cannot be started.</summary>
    bool Load(out string? error);

    /// <summary>Unloads the model and frees its VRAM. Blocks until any request that is running has finished.</summary>
    void Eject();
}

internal enum AiModelState
{
    Unloaded,
    Loading,
    Loaded,
    Ejecting,
}

/// <summary>
/// Keeps at most one AI model resident in VRAM. Loading a model first ejects every other loaded model, whichever way the load
/// was started: the Load button of a panel, the first Generate / Transcribe / brush stroke that has to start the model on demand,
/// or an MCP tool.
/// </summary>
/// <remarks>
/// Lock order is always <c>SwitchGate</c> then a worker's own gate. A worker never takes <c>SwitchGate</c> while it holds its gate
/// (its requests only call <see cref="Activate"/> before they lock), so a load and an eject can never wait on each other.
/// </remarks>
internal static class AiModelManager
{
    /// <summary>Serializes every load and eject across all models.</summary>
    private static readonly object SwitchGate = new();

    /// <summary>Guards <see cref="Models"/> and <see cref="Transitions"/> (held only for a moment, never across a load).</summary>
    private static readonly object StateGate = new();

    private static readonly List<IAiModel> Models = [];
    private static readonly Dictionary<IAiModel, AiModelState> Transitions = new();

    static AiModelManager()
    {
        AiInstallService.Instance.BeforeUninstallAsync = async packageId =>
        {
            IAiModel[] matches;
            lock (StateGate)
            {
                matches = Models.Where(m => string.Equals(m.PackageId, packageId, StringComparison.OrdinalIgnoreCase)).ToArray();
            }
            foreach (IAiModel m in matches)
            {
                if (m.IsBusy)
                    throw new InvalidOperationException($"{m.Name} is currently running a job. Wait for it to finish before uninstalling.");
                if (m.IsLoaded)
                    await EjectAsync(m).ConfigureAwait(false);
            }
        };
    }

    /// <summary>Raised, on any thread, whenever a model loads, ejects, starts or finishes a job, or its process dies.</summary>
    public static event Action? Changed;

    /// <summary>Makes a model known to the manager so loading another model can eject it. Called by the model's own constructor.</summary>
    public static void Register(IAiModel model)
    {
        lock (StateGate)
        {
            if (!Models.Contains(model))
                Models.Add(model);
        }
    }

    public static AiModelState StateOf(IAiModel model)
    {
        lock (StateGate)
        {
            if (Transitions.TryGetValue(model, out AiModelState transition))
                return transition;
        }
        return model.IsLoaded ? AiModelState.Loaded : AiModelState.Unloaded;
    }

    public static void NotifyChanged()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AiModels] Change listener failed: {ex.Message}");
        }
    }

    /// <summary>
    /// Makes <paramref name="model"/> the one model in VRAM: every other loaded model is ejected first, then this one is loaded
    /// (when it is not already). Blocking and possibly slow, so call it off the UI thread.
    /// Fails, ejecting nothing, when another loaded model is in the middle of a job.
    /// </summary>
    public static bool Activate(IAiModel model, out string? error)
    {
        error = null;
        lock (SwitchGate)
        {
            IAiModel[] loadedOthers = Others(model).Where(m => m.IsLoaded).ToArray();
            if (loadedOthers.Length == 0 && model.IsLoaded)
                return true;

            IAiModel? working = loadedOthers.FirstOrDefault(m => m.IsBusy);
            if (working != null)
            {
                error = $"{model.Name} can't be loaded while {working.Name} is working. Try again when it has finished.";
                return false;
            }

            // Shown as loading from here on: the others are ejected first, then this model starts.
            SetTransition(model, AiModelState.Loading);
            try
            {
                // The others go first, so two checkpoints are never resident at once (loading before ejecting could run out of VRAM).
                foreach (IAiModel other in loadedOthers)
                    EjectLocked(other);

                if (model.IsLoaded)
                    return true;

                bool ok = model.Load(out error);
                if (!ok)
                    error ??= $"{model.Name} could not be loaded.";
                return ok;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[AiModels] Loading {model.Name} failed: {ex.Message}");
                error = ex.Message;
                return false;
            }
            finally
            {
                ClearTransition(model);
            }
        }
    }

    /// <summary>Ejects <paramref name="model"/> (does nothing when it is not loaded). Blocking, so call it off the UI thread.</summary>
    public static void Eject(IAiModel model)
    {
        lock (SwitchGate)
        {
            if (model.IsLoaded)
                EjectLocked(model);
        }
    }

    public static Task<(bool Ok, string? Error)> LoadAsync(IAiModel model) =>
        Task.Run<(bool Ok, string? Error)>(() =>
        {
            bool ok = Activate(model, out string? error);
            return (ok, error);
        });

    public static Task EjectAsync(IAiModel model) => Task.Run(() => Eject(model));

    private static IAiModel[] Others(IAiModel except)
    {
        lock (StateGate)
            return Models.Where(m => !ReferenceEquals(m, except)).ToArray();
    }

    private static void EjectLocked(IAiModel model)
    {
        SetTransition(model, AiModelState.Ejecting);
        try
        {
            model.Eject();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[AiModels] Ejecting {model.Name} failed: {ex.Message}");
        }
        finally
        {
            ClearTransition(model);
        }
    }

    private static void SetTransition(IAiModel model, AiModelState state)
    {
        lock (StateGate)
            Transitions[model] = state;
        NotifyChanged();
    }

    private static void ClearTransition(IAiModel model)
    {
        lock (StateGate)
            Transitions.Remove(model);
        NotifyChanged();
    }
}
