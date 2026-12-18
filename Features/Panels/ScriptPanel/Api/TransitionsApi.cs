namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.TextEffectsPanel;
using SparkyEdit.TimelinePanel.Core;
using SparkyEdit.TransitionsPanel;
using System;
using System.Collections.Generic;
using System.Linq;
using TransitionCommands = global::SparkyEdit.TimelinePanel.Features.TransitionCommands;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;
using TlTransition = global::SparkyEdit.TimelinePanel.Core.Transition;

/// <summary>
/// Transitions: <c>Between</c> two touching clips, or fade a single clip in/out with <c>In</c> / <c>Out</c>. Looks are named in <c>Sparky.Catalog()</c> ("crossdissolve", "slide", "zoom", "wipe", ...).
/// Picture transitions work on 2D clips (video, image, text) and audio transitions on audio clips; 3D objects cannot have one.
/// </summary>
public sealed class TransitionsApi
{
    private readonly RecipesApi? _recipes;

    internal TransitionsApi(RecipesApi? recipes = null) => _recipes = recipes;

    /// <summary>
    /// Stage 09, a transition from clip <paramref name="a"/> to clip <paramref name="b"/> where A blows away as particles and reveals B: B must sit UNDER A (a lower track) and overlap A's last <paramref name="seconds"/>.
    /// It is a recipe (<see cref="RecipesApi.Disintegrate"/> on A over its last seconds), not a transition item: there is no shader way for a transition to spawn particles. One undo step. Returns the particle clip.
    /// </summary>
    public ClipHandle Disintegrate(ClipHandle a, ClipHandle b, double seconds = 1.5, string preset = "dust", double direction = 0)
    {
        if (_recipes == null)
            throw new InvalidOperationException("Recipes are not available.");
        if (a == null || b == null)
            throw new ArgumentNullException(a == null ? nameof(a) : nameof(b));
        if (b.Track >= a.Track)
            throw new InvalidOperationException($"B must be on a LOWER track than A (B is under A and shows through where A has gone): A is on track {a.Track}, B on track {b.Track}.");
        double from = a.End - seconds;
        if (from < a.Start - 1e-6 || b.Start > from + 1e-6 || b.End < a.End - 1e-6)
            throw new InvalidOperationException($"B ({b.Start:0.###}s to {b.End:0.###}s) must cover the last {seconds:0.###} s of A ({from:0.###}s to {a.End:0.###}s).");
        return _recipes.Disintegrate(a, from, seconds, preset, direction);
    }

    /// <summary>
    /// Makes a custom transition from HLSL. Custom transitions are kept completely apart from the built-in ones: they are NOT in the built-in list of the Transitions panel, they live in its Library (the books icon beside the magnifier), and nowhere else.
    /// The shader is compiled first: when it does not compile nothing is added and the exception carries the compiler message. It is saved IN THE PROJECT FILE (Documents\SparkyEdit\your project), so it opens with the project and is not in other projects.
    /// The same id again replaces your earlier version.
    /// <paramref name="paramsJson"/> is an optional JSON array of sliders, e.g. <c>[{"name":"Amount","default":100,"min":0,"max":100}]</c> (read in the shader as t.values.x, .y, ...).
    /// Returns what was made.
    /// </summary>
    public string Create(string id, string name, string category, string description, string hlsl, string paramsJson = "")
    {
        Ui.Cancel.ThrowIfCancellationRequested();
        var a = new Newtonsoft.Json.Linq.JObject
        {
            ["id"] = id,
            ["name"] = name,
            ["category"] = category,
            ["description"] = description,
            ["hlsl"] = hlsl,
        };
        if (!string.IsNullOrWhiteSpace(paramsJson))
            a["params"] = paramsJson;
        SparkyEdit.Mcp.McpResult result = SparkyEdit.Mcp.McpCreate.CreateTransitionForScript(a).GetAwaiter().GetResult();
        if (result.IsError)
            throw new InvalidOperationException(result.TextContent());
        return result.TextContent();
    }


    /// <summary>Every transition on the timeline.</summary>
    public IReadOnlyList<TransitionHandle> All => Ui.Run(() => TimelineEditor.Transitions.GetAll().Select(t => new TransitionHandle(t)).ToList());

    /// <summary>The transitions that touch a clip.</summary>
    public IReadOnlyList<TransitionHandle> Of(ClipHandle clip)
    {
        if (clip == null)
            throw new ArgumentNullException(nameof(clip));
        return Ui.Run(() => TransitionsOf(clip.Clip).Select(t => new TransitionHandle(t)).ToList());
    }

    /// <summary>
    /// Joins two clips with a transition across their cut. The clips must be on the same track, both compatible 2D visual clips (or both audio), and TOUCH (<c>left.End == right.Start</c>).
    /// <paramref name="seconds"/> is the total length (half is taken from the end of the left clip, half from the start of the right one).
    /// </summary>
    public TransitionHandle Between(ClipHandle left, ClipHandle right, string name = "crossdissolve", double seconds = 1.0)
    {
        if (left == null || right == null)
            throw new ArgumentNullException(left == null ? nameof(left) : nameof(right));

        return Ui.Run(() =>
        {
            left.Alive();
            right.Alive();
            if (left.Clip.TrackIndex != right.Clip.TrackIndex)
                throw new InvalidOperationException($"Clips #{left.Id} and #{right.Id} are on different tracks; a transition between clips needs them on the same track.");
            if (left.Clip.End != right.Clip.Start)
                throw new InvalidOperationException($"Clips #{left.Id} and #{right.Id} do not touch (the first ends at {left.Clip.End / ApiUtil.Fps():0.###}s, the second starts at {right.Clip.Start / ApiUtil.Fps():0.###}s). Move one so left.End == right.Start, or use In / Out.");

            TransitionDefinition def = Resolve(name);
            IReadOnlyList<TlTransition> added = TransitionCommands.Instance.ApplyForScript(def, [left.Clip], headOnly: false, Frames(seconds));
            TlTransition? between = added.FirstOrDefault(t => t.Type == TransitionType.Between);
            if (between == null)
                throw new InvalidOperationException($"No transition could be put between clips #{left.Id} and #{right.Id} (both must be compatible 2D visual clips, or both audio). The '{def.Name}' look may already be there.");
            return new TransitionHandle(between);
        });
    }

    /// <summary>Fades/animates the START of a clip with a transition. If another compatible clip touches the start, the transition goes between the two instead.</summary>
    public TransitionHandle In(ClipHandle clip, string name = "crossdissolve", double seconds = 1.0) => Edge(clip, name, seconds, true);

    /// <summary>Fades/animates the END of a clip with a transition. If another compatible clip touches the end, the transition goes between the two instead.</summary>
    public TransitionHandle Out(ClipHandle clip, string name = "crossdissolve", double seconds = 1.0) => Edge(clip, name, seconds, false);

    /// <summary>A text animation (a transition-type preset of the Text Effects panel such as "Fade In", "Slide Up", "Typewriter") on the START of a Text clip.</summary>
    public TransitionHandle TextIn(ClipHandle clip, string preset) => TextEdge(clip, preset, true);

    /// <summary>The same text animation played mirrored on the END of a Text clip.</summary>
    public TransitionHandle TextOut(ClipHandle clip, string preset) => TextEdge(clip, preset, false);

    /// <summary>Removes every transition that touches the clip.</summary>
    public void Remove(ClipHandle clip)
    {
        if (clip == null)
            throw new ArgumentNullException(nameof(clip));
        Ui.Run(() =>
        {
            List<TlTransition> list = TransitionsOf(clip.Clip).ToList();
            if (list.Count > 0)
                TimelineEditor.Transitions.Delete(list);
        });
    }

    /// <summary>Removes one transition.</summary>
    public void Remove(TransitionHandle transition)
    {
        if (transition == null)
            throw new ArgumentNullException(nameof(transition));
        Ui.Run(() => TimelineEditor.Transitions.Delete([transition.Transition]));
    }

    // ---------------------------------------------------------------- internals

    private static TransitionHandle Edge(ClipHandle clip, string name, double seconds, bool head)
    {
        if (clip == null)
            throw new ArgumentNullException(nameof(clip));
        return Ui.Run(() =>
        {
            clip.Alive();
            TransitionDefinition def = Resolve(name);
            IReadOnlyList<TlTransition> added = TransitionCommands.Instance.ApplyForScript(def, [clip.Clip], head, Frames(seconds));
            TlTransition? made = added.FirstOrDefault();
            if (made == null)
                throw new InvalidOperationException($"The '{def.Name}' transition is already on that edge of clip #{clip.Id}.");
            return new TransitionHandle(made);
        });
    }

    private static TransitionHandle TextEdge(ClipHandle clip, string preset, bool head)
    {
        if (clip == null)
            throw new ArgumentNullException(nameof(clip));
        return Ui.Run(() =>
        {
            clip.Alive();
            TextEffectPreset p = EffectsApi.FindPreset(preset);
            if (!p.IsTransition)
                throw new ArgumentException($"'{p.Name}' is a look or emphasis preset, not a transition. Use Sparky.Effects.ApplyTextPreset for it. Transition presets: {ApiUtil.List(TextEffectLibrary.All.Where(x => x.IsTransition).Select(x => x.Name), 60)}.");
            IReadOnlyList<TlTransition> added = TransitionCommands.Instance.ApplyTextForScript(p, [clip.Clip], head);
            TlTransition? made = added.FirstOrDefault();
            if (made == null)
                throw new InvalidOperationException($"The '{p.Name}' text transition is already on that edge of clip #{clip.Id}.");
            return new TransitionHandle(made);
        });
    }

    private static IEnumerable<TlTransition> TransitionsOf(TlClip clip) =>
        TimelineEditor.Transitions.GetAll().Where(t => ReferenceEquals(t.ClipLeft, clip) || ReferenceEquals(t.ClipRight, clip));

    private static int Frames(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds <= 0)
            throw new ArgumentOutOfRangeException(nameof(seconds), "A transition needs a length greater than 0 seconds.");
        return Math.Clamp(ApiUtil.ToFrames(seconds), 1, global::SparkyEdit.TimelinePanel.Core.Limits.MaxTransitionLength);
    }

    internal static TransitionDefinition Resolve(string? name)
    {
        string n = ApiUtil.Norm(string.IsNullOrWhiteSpace(name) ? TransitionLibrary.DefaultId : name);
        TransitionDefinition? found = TransitionLibrary.Every.FirstOrDefault(d => ApiUtil.Norm(d.Id) == n) ?? TransitionLibrary.Every.FirstOrDefault(d => ApiUtil.Norm(d.Name) == n);
        return found ?? throw new ArgumentException($"There is no transition '{name}'. Transitions: {ApiUtil.List(TransitionLibrary.All.Concat(TransitionLibrary.Custom).Select(d => d.Id), 80)}.");
    }
}
