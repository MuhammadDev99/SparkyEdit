namespace SparkyEdit.CustomElementsPanel;

using Avalonia.Input;
using SparkyEdit.AssetPanel;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

/// <summary>
/// A drag of an element card from the Custom Elements panel to the timeline. Both ends live in this process, so the element travels through <see cref="Current"/>; the OS drag only needs some payload
/// (a private app format other programs ignore). Same idea as <c>ParticleDrag</c>.
/// <para>
/// The element is only imported into the project when the card is DROPPED (a cancelled drag leaves nothing in the asset panel). While the pointer is over the timeline, <see cref="Ghost"/> stands in for it:
/// a throw-away custom asset that is never added to the project, so the timeline can draw its translucent preview clip like it does for an asset drag.
/// </para>
/// </summary>
internal static class CustomElementDrag
{
    private static readonly DataFormat<string> ElementPath = DataFormat.CreateStringApplicationFormat("sparkyedit-custom-element");

    private static Func<CustomElementLibrary.Element, int?, int?, Task>? _place;
    private static IReadOnlyList<Asset>? _ghost;

    /// <summary>The element being dragged, or null when no element drag is running.</summary>
    public static CustomElementLibrary.Element? Current { get; private set; }

    /// <summary>The stand-in for the dragged element while it is over the timeline (the same list instance for the whole drag, because the timeline tells "still the same drag" by reference).</summary>
    public static IReadOnlyList<Asset>? Ghost => _ghost;

    public static void Begin(CustomElementLibrary.Element element, Func<CustomElementLibrary.Element, int?, int?, Task> place)
    {
        Current = element;
        _place = place;
        _ghost = [CustomAsset.FromFile(element.ManifestPath)];
    }

    /// <summary>Raised when the drag is over (dropped or cancelled), so the timeline can drop its preview.</summary>
    public static event Action? Ended;

    public static void End()
    {
        Current = null;
        _place = null;
        _ghost = null;
        Ended?.Invoke();
    }

    /// <summary>The card was dropped on the timeline at <paramref name="frame"/> / <paramref name="track"/>: import the element and put its clip there. It takes what it needs right here, because <see cref="End"/> runs as soon as the drag call returns.</summary>
    public static Task DropAsync(int frame, int track)
    {
        CustomElementLibrary.Element? element = Current;
        Func<CustomElementLibrary.Element, int?, int?, Task>? place = _place;
        return element == null || place == null ? Task.CompletedTask : place(element, frame, track);
    }

    /// <summary>The payload handed to the OS drag. The only place that builds an outgoing element data transfer.</summary>
    public static DataTransfer CreateTransfer()
    {
        var transfer = new DataTransfer();
        transfer.Add(DataTransferItem.Create(ElementPath, Current?.ManifestPath ?? string.Empty));
        return transfer;
    }
}
