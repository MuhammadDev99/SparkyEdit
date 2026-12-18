namespace SparkyEdit.TimelinePanel.Core;

using System;

public static class Timecode
{
    public static double ToFps(this FrameRate frameRate) =>
        frameRate switch
        {
            FrameRate.Fps10 => 10.0,
            FrameRate.Fps12 => 12.0,
            FrameRate.Fps12_5 => 12.5,
            FrameRate.Fps15 => 15.0,
            FrameRate.Fps23_976 => 24.0,
            FrameRate.Fps24 => 24.0,
            FrameRate.Fps25 => 25.0,
            FrameRate.Fps29_95 => 30.0,
            FrameRate.Fps29_97 => 30.0,
            FrameRate.Fps30 => 30.0,
            FrameRate.Fps50 => 50.0,
            FrameRate.Fps59_94 => 60.0,
            FrameRate.Fps60 => 60.0,
            FrameRate.Fps90 => 90.0,
            FrameRate.Fps120 => 120.0,
            _ => 30.0,
        };

    /// <summary>
    /// Ruler label: only the units that are needed. Under a minute just seconds ("5s"), under an hour "M:SS", from an hour "H:MM:SS".
    /// When the ruler is zoomed in so far that its ticks fall between seconds (<paramref name="step"/> is not a whole number of
    /// seconds) a tick that is not on a whole second gets the frame count appended: "5s:12f", "1:05:12f".
    /// MUST stay in step with the label code of TrackLane.frag (ItemType 36).
    /// </summary>
    public static string FormatRuler(int frames, int fps, int step)
    {
        if (fps <= 0)
            fps = 30;

        int f = Math.Max(0, frames);
        int frame = f % fps;
        int totalSeconds = f / fps;
        int seconds = totalSeconds % 60;
        int totalMinutes = totalSeconds / 60;
        int minutes = totalMinutes % 60;
        int hours = totalMinutes / 60;

        string time = hours > 0 ? $"{hours}:{minutes:D2}:{seconds:D2}" : totalMinutes > 0 ? $"{minutes}:{seconds:D2}" : $"{seconds}s";
        return step > 0 && step % fps != 0 && frame != 0 ? $"{time}:{frame}f" : time;
    }

    public static string Format(int totalFrames, FrameRate frameRate)
    {
        int fps = (int)Math.Round(frameRate.ToFps());
        if (fps <= 0)
            fps = 30;

        int f = Math.Max(0, totalFrames);
        int frame = f % fps;
        int totalSeconds = f / fps;
        int seconds = totalSeconds % 60;
        int totalMinutes = totalSeconds / 60;
        int minutes = totalMinutes % 60;
        int hours = totalMinutes / 60;

        return $"{hours:D2}:{minutes:D2}:{seconds:D2}:{frame:D2}";
    }
}
