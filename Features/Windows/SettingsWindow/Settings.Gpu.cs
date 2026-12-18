namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

// The "Graphics" page: which graphics card SparkyEdit decodes / renders on, and which one the local AI tools run on.
public sealed partial class SettingsWindow
{
    /// <summary>
    /// A GPU selector. <paramref name="isAi"/> false: the card for decoding and rendering (all hardware GPUs, applied at the next start).
    /// True: the NVIDIA card the AI tools use (applied when an AI tool starts). "Automatic" (empty) changes nothing. Cards are looked up in the
    /// background so the window opens at once; "Refresh" looks again (a card was plugged in, a driver came back).
    /// </summary>
    private static Control MakeGpuChoice(List<Action> refreshers, ISettingsOperations store, bool isAi)
    {
        var items = new List<(string Value, string Label)>();
        var combo = new ComboBox { MinWidth = 400, FontSize = 14 };
        var refreshBtn = new Button { Content = Loc.T("Refresh"), FontSize = 14, Padding = new Thickness(16, 8) };
        var note = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[10], TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };
        IReadOnlyList<GpuInfo> gpus = [];
        bool detecting = true;
        bool updating = false;

        string Saved() => (isAi ? store.Current.AiGpu : store.Current.RenderGpu) ?? string.Empty;

        void Populate()
        {
            updating = true;
            try
            {
                string saved = Saved();
                items.Clear();
                items.Add((string.Empty, Loc.T("Automatic")));

                bool found = false;
                foreach (GpuInfo gpu in gpus)
                {
                    items.Add((gpu.Id, gpu.Label));
                    if (string.Equals(gpu.Id, saved, StringComparison.OrdinalIgnoreCase))
                        found = true;
                }

                // A card that was chosen but is not there now (unplugged, driver missing): keep showing the choice instead of silently dropping it.
                if (!detecting && saved.Length > 0 && !found)
                    items.Add((saved, (isAi ? Loc.T("Chosen NVIDIA GPU") : saved) + " " + Loc.T("(not found)")));
                else if (detecting && saved.Length > 0)
                    items.Add((saved, isAi ? Loc.T("Chosen NVIDIA GPU") : saved));

                combo.ItemsSource = items.ConvertAll(i => i.Label);
                int idx = items.FindIndex(i => string.Equals(i.Value, saved, StringComparison.OrdinalIgnoreCase));
                combo.SelectedIndex = idx >= 0 ? idx : 0;
            }
            finally
            {
                updating = false;
            }

            combo.IsEnabled = !detecting;
            refreshBtn.IsEnabled = !detecting;
            if (detecting)
                note.Text = Loc.T("Looking for graphics cards...");
            else if (isAi)
                note.Text = gpus.Count == 0
                    ? Loc.T("No NVIDIA GPU was found, so the AI tools use their default device.")
                    : Loc.T("Applies the next time an AI tool starts. A tool that is already loaded keeps its GPU until you eject it.");
            else if (!string.Equals(Saved(), GpuCatalog.StartupRenderGpu, StringComparison.Ordinal))
                note.Text = OperatingSystem.IsLinux() ? Loc.T("Restart SparkyEdit to decode on this GPU.") : Loc.T("Restart SparkyEdit to render and decode on this GPU.");
            else
                note.Text = gpus.Count == 0 ? Loc.T("No GPU list is available on this computer.") : string.Empty;
            note.IsVisible = !string.IsNullOrEmpty(note.Text);
        }

        void Load(bool refresh)
        {
            detecting = true;
            Populate();
            _ = Task.Run(() => isAi ? GpuCatalog.ListAiGpus(refresh) : GpuCatalog.ListRenderGpus())
                .ContinueWith(t =>
                {
                    IReadOnlyList<GpuInfo> result = t.IsCompletedSuccessfully ? t.Result : [];
                    Dispatcher.UIThread.Post(() =>
                    {
                        gpus = result;
                        detecting = false;
                        Populate();
                    });
                }, TaskScheduler.Default);
        }

        combo.SelectionChanged += (_, _) =>
        {
            if (updating || combo.SelectedIndex < 0 || combo.SelectedIndex >= items.Count)
                return;
            string picked = items[combo.SelectedIndex].Value;
            store.Update(s => isAi ? s with { AiGpu = picked } : s with { RenderGpu = picked });
        };

        refreshBtn.Click += (_, _) => Load(refresh: true);

        refreshers.Add(Populate);
        Load(refresh: false);

        return new StackPanel
        {
            Orientation = Orientation.Vertical,
            Children =
            {
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { combo, refreshBtn } },
                note,
            },
        };
    }
}
