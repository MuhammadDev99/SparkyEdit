namespace SparkyEdit.TimelinePanel.Core;

using SparkyEdit.AssetPanel;
using System.Collections.Generic;

public enum TransitionType
{
    Between,
    Head,
    Tail,
}

public class Transition
{
    public static int GenerateNextId() => IdGenerator<Transition>.Next();

    private int _id = IdGenerator<Transition>.Next();
    public int Id
    {
        get => _id;
        init
        {
            _id = value;
            IdGenerator<Transition>.Track(value);
        }
    }

    public required Asset Asset { get; init; }
    public required TransitionType Type { get; init; }

    public Clip? ClipLeft { get; set; }
    public Clip? ClipRight { get; set; }

    public int LeftDuration { get; set; }
    public int RightDuration { get; set; }
    public bool IsSelected { get; set; }

    public Track? Track => ClipLeft?.Track ?? ClipRight?.Track;
    public int TotalDuration => LeftDuration + RightDuration;
    public int Start => ClipLeft != null ? ClipLeft.End - LeftDuration : (ClipRight?.Start ?? 0);
    public int End => Start + TotalDuration;
}

public enum TransitionEdge
{
    Right,
    Left,
}

public interface ITransitionOperations
{
    void Select(IReadOnlyList<Transition> transitions);
    void Deselect();
    void Deselect(IReadOnlyList<Transition> transitions);
    IReadOnlyList<Transition> GetSelected();
    IReadOnlyList<Transition> GetAll();
    void Delete(IReadOnlyList<Transition> transitions);
    void Resize(IReadOnlyList<Transition> transitions, TransitionEdge edge, int delta);
    void Add(IReadOnlyList<Transition> transitions);
    void GoToNext();
    void GoToPrevious();
    void GoToFirst();
    void GoToLast();
    IReadOnlyList<Transition> GetInInterval(IReadOnlyList<Track> tracks, int inFrame, int outFrame);
    void Slide(IReadOnlyList<Transition> transitions, int delta);
}
