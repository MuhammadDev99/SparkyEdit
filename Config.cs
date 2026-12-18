namespace SparkyEdit;

public static class Config
{
    public static double TracksHorizontalScrollSpeed = 40.0;
    public static double TracksVerticalScrollSpeed = 30.0;
    public static int MaxZoomTimelineFrames = 10;
    public static double MaxZoomTimelineHeadroom = 1.3;
    public static double TimelineZoom = 0.5;
    public const double EmptyTimelineFrames = 300;
    public static double DefaultTrackHeight = 50;
    public const double MaxTrackHeight = 100;
    public const double MinTrackHeight = 25;


    public static bool GenerateStressClips = false;
    public const int StressClipCount = 50_000;
    public const int StressTrackCount = 50;
}