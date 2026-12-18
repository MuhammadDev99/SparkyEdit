using SparkyEdit.TimelinePanel.Core;
using System.Collections.Generic;

namespace SparkyEdit.TimelinePanel.Features;

public class TransitionSync : IUISyncable<Transition>, ISingleton<TransitionSync>
{
    public static TransitionSync Instance { get; } = new();

    private readonly List<TransitionViewState> _views = [];
    private readonly Dictionary<Transition, TransitionViewState> _byTransition = [];

    private TransitionSync() { }

    public bool TryGetView(Transition transition, out TransitionViewState view) =>
        _byTransition.TryGetValue(transition, out view!);

    public void Add(IReadOnlyList<Transition> items)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null)
            return;

        for (int i = 0; i < items.Count; i++)
        {
            Transition transition = items[i];
            if (_byTransition.ContainsKey(transition))
                continue;

            var view = new TransitionViewState
            {
                Model = transition,
                Title = transition.Asset?.Name ?? $"Transition #{transition.Id}",
            };
            _byTransition[transition] = view;
            _views.Add(view);
        }

        state.Transitions = _views;
    }

    /// <summary>Forgets every view (project open: the next <see cref="Add"/> builds them for the new timeline).</summary>
    public void Reset()
    {
        _views.Clear();
        _byTransition.Clear();
        if (TimelineContext.Instance.ActiveState is { } state)
            state.Transitions = _views;
    }

    public void Refresh(IReadOnlyList<Transition> items)
    {
        // Geometry is read from the Transition model at render time; nothing cached here.
    }

    public void Remove(IReadOnlyList<Transition> items)
    {
        var state = TimelineContext.Instance.ActiveState;
        if (state == null)
            return;

        HashSet<TransitionViewState> gone = new(items.Count);
        for (int i = 0; i < items.Count; i++)
        {
            if (_byTransition.Remove(items[i], out var view))
                gone.Add(view);
        }

        if (gone.Count > 0)
            _views.RemoveAll(gone.Contains);

        state.Transitions = _views;
    }
}
