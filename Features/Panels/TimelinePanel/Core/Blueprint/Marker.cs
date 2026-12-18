namespace SparkyEdit.TimelinePanel.Core;

using System.Collections.Generic;

public class Marker
{
    public static int GenerateNextId() => IdGenerator<Marker>.Next();

    private int _id = IdGenerator<Marker>.Next();
    public int Id
    {
        get => _id;
        init
        {
            _id = value;
            IdGenerator<Marker>.Track(value);
        }
    }

    public int Start { get; set; }
    public string Name { get; set; } = string.Empty;
    public LabelColor Color { get; set; } = LabelColor.Green;
    public bool IsSelected { get; set; }
}

public record SetNameMarker(Marker Marker, string Name);

public interface IMarkerOperations
{
    void Add(IReadOnlyList<Marker> markers);
    void AddAtPlayhead(Marker marker);
    void Delete(IReadOnlyList<Marker> markers);
    void Clear();
    void Move(IReadOnlyList<Marker> markers, int frameDelta);
    void SetColor(IReadOnlyList<Marker> markers, LabelColor color);
    void Select(IReadOnlyList<Marker> markers);
    void Deselect();
    IReadOnlyList<Marker> GetSelected();
    IReadOnlyList<Marker> GetAll();
    void SetName(IReadOnlyList<SetNameMarker> setNames);
    void GoToNext();
    void GoToPrevious();
    void GoToFirst();
    void GoToLast();
    IReadOnlyList<Marker> GetInInterval(int inFrame, int outFrame, Timeline? timeline = null);
}
