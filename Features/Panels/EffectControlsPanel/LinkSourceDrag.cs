namespace SparkyEdit.EffectControlsPanel;

using Avalonia.Input;
using System;
using TlClip = global::SparkyEdit.TimelinePanel.Core.Clip;

/// <summary>
/// What a "Clip Source" drag of a Link carries: the clip the Link sits on, a check that says whether a clip of the timeline may become its source (null = yes, else the reason it may not),
/// and what to do when it is dropped there. The timeline asks <see cref="Check"/> while the pointer moves (green / red tint and the cursor, like an effect card) and calls <see cref="Drop"/> on release.
/// </summary>
public sealed record LinkSourceRequest(TlClip Owner, Func<TlClip, string?> Check, Action<TlClip> Drop);

/// <summary>
/// A drag from the Link's "Clip Source" handle to a clip of the timeline. Both ends live in this process, so the request travels through <see cref="Current"/>; the OS drag only needs some payload
/// (a private app format other programs ignore). Same idea as <c>EffectDrag</c> and <c>TrackDrag</c>.
/// </summary>
public static class LinkSourceDrag
{
    private static readonly DataFormat<string> Format = DataFormat.CreateStringApplicationFormat("sparkyedit-link-source");

    /// <summary>The drag that is running, or null.</summary>
    public static LinkSourceRequest? Current { get; private set; }

    public static void Begin(LinkSourceRequest request) => Current = request;

    /// <summary>Raised when the drag is over (dropped or cancelled).</summary>
    public static event Action? Ended;

    public static void End()
    {
        Current = null;
        Ended?.Invoke();
    }

    /// <summary>The payload handed to the OS drag. The only place that builds an outgoing link-source data transfer.</summary>
    public static DataTransfer CreateTransfer()
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(Format, "link-source"));
        return transfer;
    }
}
