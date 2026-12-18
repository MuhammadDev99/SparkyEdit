using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using System;
using System.Reflection;

namespace SparkyEdit;

/// <summary>
/// The SparkyEdit icon (Assets\SparkyEdit.ico, embedded as "SparkyEdit.AppIcon.ico"). The same file is the icon of the .exe
/// (ApplicationIcon in the .csproj: Explorer, taskbar, Alt+Tab); this class gives it to every window as well (title bar).
/// </summary>
internal static class AppIcon
{
    private const string ResourceName = "SparkyEdit.AppIcon.ico";
    private const string LogoResourceName = "SparkyEdit.AppLogo.png";

    /// <summary>Loads the embedded icon, or null when it is missing (the window then simply has no icon of its own).</summary>
    public static WindowIcon? Load()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            using var stream = OperatingSystem.IsWindows()
                ? asm.GetManifestResourceStream(ResourceName)
                : asm.GetManifestResourceStream(LogoResourceName) ?? asm.GetManifestResourceStream(ResourceName);
            return stream == null ? null : new WindowIcon(stream);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AppIcon] Could not load the icon: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// The icon as a control of <paramref name="size"/> x <paramref name="size"/> (the brand mark in the startup window). Falls back to a plain accent tile when
    /// the picture is missing, so it never returns null.
    /// </summary>
    public static Control CreateLogo(double size)
    {
        try
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(LogoResourceName);
            if (stream != null)
            {
                var image = new Image { Width = size, Height = size, Source = new Bitmap(stream), Stretch = Stretch.Uniform };
                RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
                return image;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AppIcon] Could not load the logo: {ex.Message}");
        }
        return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size * 0.25), Background = new SolidColorBrush(Color.Parse("#4ca3ff")) };
    }

    /// <summary>
    /// Makes the icon the default <see cref="Window.Icon"/> of every window, including the ones created with <c>new Window</c> in the dialogs and tool windows.
    /// Call once, from App.Initialize, before the first window exists. Never throws.
    /// </summary>
    public static void ApplyToAllWindows()
    {
        try
        {
            var icon = Load();
            if (icon != null)
                Window.IconProperty.OverrideDefaultValue<Window>(icon);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[AppIcon] Could not apply the icon: {ex.Message}");
        }
    }
}
