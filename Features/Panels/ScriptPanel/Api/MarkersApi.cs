namespace SparkyEdit.ScriptPanel.Api;

using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using TlMarker = global::SparkyEdit.TimelinePanel.Core.Marker;

/// <summary>A marker on the timeline ruler.</summary>
public sealed class MarkerHandle
{
    internal MarkerHandle(TlMarker marker) => Marker = marker;

    internal TlMarker Marker { get; }

    public int Id => Marker.Id;

    /// <summary>Position in seconds.</summary>
    public double Time => Ui.Run(() => Marker.Start / ApiUtil.Fps());

    public string Name => Marker.Name;

    public string Color => Marker.Color.ToString();

    public override string ToString() => $"Marker #{Id} \"{Name}\" at {Time:0.###}s ({Color})";
}

/// <summary>Markers on the ruler of the active timeline.</summary>
public sealed class MarkersApi
{
    internal MarkersApi() { }

    public IReadOnlyList<MarkerHandle> All => Ui.Run(() => TimelineEditor.Markers.GetAll().Select(m => new MarkerHandle(m)).ToList());

    /// <summary>Adds a marker at <paramref name="time"/> seconds. Colours: Red, Orange, Amber, Yellow, Lime, Green, Emerald, Teal, Cyan, Sky, Blue, Indigo, Purple, Magenta, Pink, Brown.</summary>
    public MarkerHandle Add(double time, string name = "", string color = "Green")
    {
        return Ui.Run(() =>
        {
            if (!Enum.TryParse(color, true, out LabelColor parsed) || !Enum.IsDefined(parsed))
                throw new ArgumentException($"'{color}' is not a marker colour. Colours: {string.Join(", ", Enum.GetNames<LabelColor>())}.");
            int frame = ApiUtil.ToFrames(time);
            if (frame < 0)
                throw new ArgumentOutOfRangeException(nameof(time), "A marker cannot be before 0 seconds.");

            var marker = new TlMarker { Start = frame, Name = name ?? string.Empty, Color = parsed };
            TimelineEditor.Markers.Add([marker]);
            return new MarkerHandle(marker);
        });
    }

    public void Delete(MarkerHandle marker)
    {
        if (marker == null)
            throw new ArgumentNullException(nameof(marker));
        Ui.Run(() => TimelineEditor.Markers.Delete([marker.Marker]));
    }

    /// <summary>Removes every marker.</summary>
    public void Clear() => Ui.Run(TimelineEditor.Markers.Clear);
}
