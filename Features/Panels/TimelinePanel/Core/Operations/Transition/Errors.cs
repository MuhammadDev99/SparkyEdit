namespace SparkyEdit.TimelinePanel.Core;

public static class TransitionErrors
{
    public const string TwoDOnlyTitle = "Transitions need a 2D clip";

    public const string TwoDOnlyMessage =
        "Transitions only work on 2D clips: video, images, text, vector shapes and sequences that are not switched to 3D. "
        + "3D objects, lights, cameras and adjustment layers cannot have one. Audio clips have their own transitions (crossfades and fades).";

    public const string AudioOnlyTitle = "Audio transitions need an audio clip";

    public const string AudioOnlyMessage =
        "Audio transitions (crossfades and fades) only work on audio clips. Video, images, text and shapes use the picture transitions.";
}
