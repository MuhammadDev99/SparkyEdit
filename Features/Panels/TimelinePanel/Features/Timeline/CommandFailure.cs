namespace SparkyEdit.TimelinePanel.Features;

using SparkyEdit.Features;
using SparkyEdit.TimelinePanel.Core;
using System;

/// <summary>How a command reports that it failed.</summary>
internal static class CommandFailure
{
    /// <summary>
    /// An illegal operation (locked track, nothing that fits, invalid argument, ...) is not worth a
    /// message: the playhead buzzes and the reason goes to the log. Anything else is an unexpected
    /// failure and still gets an error notification.
    /// </summary>
    public static void Report(string errorTitle, Exception ex)
    {
        if (ex is InvalidOperationException or ArgumentException)
        {
            SparkyLogger.Log(ex.Message, errorTitle, "Timeline");
            Playhead.Buzz();
            return;
        }

        NotificationPortal.Instance.Show(
            new Notification
            {
                Type = NotificationType.Error,
                Title = errorTitle,
                Content = ex.Message,
                DurationMs = 6000,
            }
        );
    }
}
