using System.Collections.Generic;

namespace SparkyEdit.Features;

public enum NotificationType
{
    Information,
    Warning,
    Error
}

public class Notification
{
    public NotificationType Type { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Content { get; init; } = string.Empty;
    public int DurationMs { get; init; }
}

public interface INotificationOperations
{
    void Show(Notification notifications);
    void Show(IReadOnlyList<Notification> notifications);
    void Clear();
    void Close(Notification notification);
}

public sealed record NotificationCloseTag(Notification Notification);
