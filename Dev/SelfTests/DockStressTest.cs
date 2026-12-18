namespace SparkyEdit.Dev.SelfTests;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using SparkyEdit.Features;
using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// <c>SparkyEdit --dock-stress</c> drives the dock manager at random in real windows with dummy panels (some of them native child windows, like the viewer):
/// toggle, drag, float, dock back, close a floating window, switch presets. Fails on any exception or broken layout. Uses a temporary settings folder.
/// </summary>
public static class DockStressTest
{
    public const string Flag = "--dock-stress";
    private const int Steps = 1500;

    private sealed class NativePanel : NativeControlHost;

    private sealed class StressApp : Application
    {
        public override void Initialize() => Styles.Add(new FluentTheme());

        public override void OnFrameworkInitializationCompleted()
        {
            var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
            var window = new Window { Width = 1400, Height = 850, Title = "Dock stress test" };
            var manager = new DockWorkspaceManager(window);
            string[] ids = [DockPresets.ViewerId, DockPresets.TimelineId, DockPresets.AssetsId, "tool_a", "tool_b", "tool_c", DockPresets.SceneViewerId];
            foreach (string id in ids)
            {
                bool required = id == DockPresets.ViewerId || id == DockPresets.TimelineId;
                bool tool = id == DockPresets.AssetsId || id.StartsWith("tool_", StringComparison.Ordinal);
                bool native = required || id == "tool_a" || id == DockPresets.SceneViewerId;
                manager.Register(new DockPanelDescriptor(id, id,
                    () => native ? new Border { Child = new NativePanel() } : new ScrollViewer { Content = new TextBlock { Text = id } },
                    Required: required, KeepAlive: tool, Group: tool ? DockPresets.ToolsGroup : null));
            }
            window.Content = manager.MainHost;
            desktop.MainWindow = window;
            Console.WriteLine("app started");
            window.Opened += (_, _) =>
            {
                Console.WriteLine("window opened");
                manager.ApplyPreset("Editing");
                Drive(manager, ids, desktop);
            };
            base.OnFrameworkInitializationCompleted();
        }

        private static void Drive(DockWorkspaceManager manager, string[] ids, IClassicDesktopStyleApplicationLifetime desktop)
        {
            var random = new Random(1);
            int step = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(8) };
            timer.Tick += (_, _) =>
            {
                try
                {
                    Check(manager, step);
                    if (step % 50 == 0)
                        Console.WriteLine($"step {step}, floating windows {manager.AllHosts().Count() - 1}");
                    if (++step > Steps)
                    {
                        timer.Stop();
                        Console.WriteLine($"DockStressTest: {Steps} steps passed");
                        desktop.Shutdown(0);
                        return;
                    }
                    string id = ids[random.Next(ids.Length)];
                    DockHost? host = manager.AllHosts().FirstOrDefault(h => DockTreeOps.FindTabsForPanel(h.RootNode, id) != null);
                    switch (random.Next(8))
                    {
                        case 0 or 1:
                            manager.TogglePanel(id);
                            break;
                        case 2 when host != null:
                            manager.PopOutPanel(host, id);
                            break;
                        case 3 when host != null && !ReferenceEquals(host, manager.MainHost):
                            manager.DockBackToMain(host, id);
                            break;
                        case 4 or 5 when host != null:
                            // Drop on a random point of a random tab group (or far outside every window)
                            DockHost target = manager.AllHosts().ElementAt(random.Next(manager.AllHosts().Count()));
                            var groups = target.TabGroups.ToList();
                            if (groups.Count == 0 || TopLevel.GetTopLevel(target) == null)
                                break;
                            Rect r = groups[random.Next(groups.Count)].Bounds;
                            PixelPoint point = random.Next(10) == 0
                                ? new PixelPoint(-4000, -4000)
                                : target.PointToScreen(new Point(r.X + r.Width * random.NextDouble(), r.Y + r.Height * random.NextDouble()));
                            manager.CompleteDrag(host, id, point);
                            break;
                        case 6 when random.Next(10) == 0:
                            manager.ApplyPreset(DockPresets.Names[random.Next(DockPresets.Names.Count)]);
                            break;
                        case 7 when host != null && !ReferenceEquals(host, manager.MainHost):
                            (TopLevel.GetTopLevel(host) as Window)?.Close();
                            break;
                    }
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"DockStressTest FAILED at step {step}: {ex}");
                    desktop.Shutdown(1);
                }
            };
            timer.Start();
        }

        private static void Check(DockWorkspaceManager manager, int step)
        {
            var all = manager.AllHosts().SelectMany(h => DockTreeOps.PanelsInOrder(h.RootNode)).ToList();
            if (all.Count != all.Distinct().Count())
                throw new InvalidOperationException($"a panel is listed twice at step {step}: {string.Join(",", all)}");
            if (!all.Contains(DockPresets.ViewerId) || !all.Contains(DockPresets.TimelineId))
                throw new InvalidOperationException($"viewer or timeline lost at step {step}: {string.Join(",", all)}");
        }
    }

    public static int Run(string[] args) =>
        AppBuilder.Configure<StressApp>().UsePlatformDetect().StartWithClassicDesktopLifetime(args, Avalonia.Controls.ShutdownMode.OnMainWindowClose);
}
