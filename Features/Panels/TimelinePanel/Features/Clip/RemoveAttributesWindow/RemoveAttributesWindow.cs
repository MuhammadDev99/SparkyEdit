namespace SparkyEdit.TimelinePanel.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using SparkyEdit.Themes;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// Selective "Remove Attributes" modal dialog matching <see cref="ClipOptionsWindow"/> styling.
/// Lists only the effects and non-default look attributes currently present on the selected unlocked clips.
/// </summary>
public sealed class RemoveAttributesWindow : ISingleton<RemoveAttributesWindow>
{
    public static RemoveAttributesWindow Instance { get; } = new();

    private Window? _window;

    private RemoveAttributesWindow() { }

    public bool IsOpen => _window != null;

    public Task<RemoveAttributesOptions?> Choose(IReadOnlyList<Clip> clips)
    {
        List<Clip> editable = [.. clips.Where(c => c.Track is { IsLocked: false })];
        if (editable.Count == 0 || !editable.Any(TimelineOperations.HasRemovableAttributes))
            return Task.FromResult<RemoveAttributesOptions?>(null);

        Close();

        var tcs = new TaskCompletionSource<RemoveAttributesOptions?>();
        ResultHolder holder = new();
        Window window = Build(clips, editable, holder);
        _window = window;

        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_window, window))
                _window = null;
            tcs.TrySetResult(holder.Result);
        };

        Window? owner = (InputDispatcher.Instance.ActiveTopLevel as Window)
            ?? (TimelineContext.Instance.ActiveCanvas is Visual v ? TopLevel.GetTopLevel(v) as Window : null);
        if (owner != null)
            _ = window.ShowDialog(owner);
        else
            window.Show();

        return tcs.Task;
    }

    public void Close()
    {
        Window? window = _window;
        _window = null;
        window?.Close();
    }

    private sealed class ResultHolder
    {
        public RemoveAttributesOptions? Result;
    }

    private sealed record EffectGroupEntry(string DefId, string Name, int ClipCount);

    private static Window Build(IReadOnlyList<Clip> allClips, List<Clip> editable, ResultHolder holder)
    {
        int lockedCount = allClips.Count - editable.Count;
        bool single = editable.Count == 1;

        // Collect distinct effects in order of first appearance, counting how many clips carry each
        List<string> builtInOrder = [];
        List<string> appliedOrder = [];
        Dictionary<string, int> effectCounts = new(StringComparer.Ordinal);
        Dictionary<string, bool> effectIsApplied = new(StringComparer.Ordinal);

        int sharedTransformCount = 0;
        int templateCount = 0;
        int colorCount = 0;
        int fxDisabledCount = 0;
        int clipDisabledCount = 0;
        int viewLockCount = 0;

        for (int i = 0; i < editable.Count; i++)
        {
            Clip clip = editable[i];
            if (clip.Effects is { Items.Count: > 0 } effects)
            {
                HashSet<string> seenOnClip = new(StringComparer.Ordinal);
                foreach (EffectInstance inst in effects.Items)
                {
                    string defId = inst.Ref.DefId;
                    if (!seenOnClip.Add(defId))
                        continue;

                    if (effectCounts.TryGetValue(defId, out int count))
                    {
                        effectCounts[defId] = count + 1;
                    }
                    else
                    {
                        effectCounts[defId] = 1;
                        bool isApplied = EffectRegistry.Find(defId)?.IsApplied == true;
                        effectIsApplied[defId] = isApplied;
                        if (isApplied)
                            appliedOrder.Add(defId);
                        else
                            builtInOrder.Add(defId);
                    }
                }
            }

            if (clip.SharedTransform != null)
                sharedTransformCount++;
            if (clip.TemplateClipId != null)
                templateCount++;
            if (clip.Color != null)
                colorCount++;
            if (!clip.FxEnabled)
                fxDisabledCount++;
            if (!clip.IsEnabled)
                clipDisabledCount++;
            if (clip.IsViewLocked)
                viewLockCount++;
        }

        List<EffectGroupEntry> builtIn = [.. builtInOrder.Select(id => new EffectGroupEntry(id, EffectRegistry.Find(id)?.Name ?? id, effectCounts[id]))];
        List<EffectGroupEntry> applied = [.. appliedOrder.Select(id => new EffectGroupEntry(id, EffectRegistry.Find(id)?.Name ?? id, effectCounts[id]))];

        List<CheckBox> allChecks = [];
        List<(string DefId, CheckBox Box)> effectChecks = [];

        CheckBox MakeItemCheck(string label, int count)
        {
            string text = !single ? $"{label} ({count} {(count == 1 ? "clip" : "clips")})" : label;
            var box = new CheckBox
            {
                Content = text,
                IsChecked = true,
                Foreground = ThemeColors.Neutral[14],
            };
            allChecks.Add(box);
            return box;
        }

        var listPanel = new StackPanel { Spacing = 4 };

        if (builtIn.Count > 0)
        {
            listPanel.Children.Add(Caption("Effects & Parameters"));
            foreach (EffectGroupEntry entry in builtIn)
            {
                CheckBox box = MakeItemCheck(entry.Name, entry.ClipCount);
                effectChecks.Add((entry.DefId, box));
                listPanel.Children.Add(box);
            }
        }

        if (applied.Count > 0)
        {
            listPanel.Children.Add(Caption("Applied Effects"));
            foreach (EffectGroupEntry entry in applied)
            {
                CheckBox box = MakeItemCheck(entry.Name, entry.ClipCount);
                effectChecks.Add((entry.DefId, box));
                listPanel.Children.Add(box);
            }
        }

        CheckBox? sharedTransformBox = null;
        CheckBox? templateBox = null;
        CheckBox? colorBox = null;
        CheckBox? fxDisabledBox = null;
        CheckBox? clipDisabledBox = null;
        CheckBox? viewLockBox = null;

        bool anyProps = sharedTransformCount > 0 || templateCount > 0 || colorCount > 0
            || fxDisabledCount > 0 || clipDisabledCount > 0 || viewLockCount > 0;

        if (anyProps)
        {
            listPanel.Children.Add(Caption("Clip Properties"));
            if (sharedTransformCount > 0)
            {
                sharedTransformBox = MakeItemCheck("Shared Transform", sharedTransformCount);
                listPanel.Children.Add(sharedTransformBox);
            }
            if (templateCount > 0)
            {
                templateBox = MakeItemCheck("Clip Template", templateCount);
                listPanel.Children.Add(templateBox);
            }
            if (colorCount > 0)
            {
                colorBox = MakeItemCheck("Label Colour", colorCount);
                listPanel.Children.Add(colorBox);
            }
            if (fxDisabledCount > 0)
            {
                fxDisabledBox = MakeItemCheck("Effects Disabled (re-enable)", fxDisabledCount);
                listPanel.Children.Add(fxDisabledBox);
            }
            if (clipDisabledCount > 0)
            {
                clipDisabledBox = MakeItemCheck("Clip Disabled (re-enable)", clipDisabledCount);
                listPanel.Children.Add(clipDisabledBox);
            }
            if (viewLockCount > 0)
            {
                viewLockBox = MakeItemCheck("Viewer Lock (unlock)", viewLockCount);
                listPanel.Children.Add(viewLockBox);
            }
        }

        var window = new Window
        {
            Title = single ? "Remove Attributes" : $"Remove Attributes ({editable.Count} clips)",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[2],
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
        };

        var removeButton = new Button
        {
            Content = "Remove",
            Foreground = ThemeColors.Neutral[14],
            MinWidth = 80,
            IsDefault = true,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };

        void RefreshRemoveEnabled()
        {
            removeButton.IsEnabled = allChecks.Any(c => c.IsChecked == true);
        }

        foreach (CheckBox box in allChecks)
            box.IsCheckedChanged += (_, _) => RefreshRemoveEnabled();

        removeButton.Click += (_, _) =>
        {
            HashSet<string> chosenEffects = new(StringComparer.Ordinal);
            foreach (var (defId, box) in effectChecks)
            {
                if (box.IsChecked == true)
                    chosenEffects.Add(defId);
            }

            holder.Result = new RemoveAttributesOptions(
                EffectDefIds: chosenEffects,
                RemoveSharedTransform: sharedTransformBox?.IsChecked == true,
                RemoveTemplate: templateBox?.IsChecked == true,
                ResetColor: colorBox?.IsChecked == true,
                ResetFxEnabled: fxDisabledBox?.IsChecked == true,
                ResetEnabled: clipDisabledBox?.IsChecked == true,
                ResetViewLock: viewLockBox?.IsChecked == true
            );
            window.Close();
        };

        var cancelButton = new Button
        {
            Content = "Cancel",
            Foreground = ThemeColors.Neutral[14],
            MinWidth = 80,
            IsCancel = true,
            HorizontalContentAlignment = HorizontalAlignment.Center,
        };
        cancelButton.Click += (_, _) => window.Close();

        var selectAllButton = new Button
        {
            Content = "Select All",
            Foreground = ThemeColors.Neutral[13],
            FontSize = 11,
            Padding = new Thickness(8, 3),
        };
        selectAllButton.Click += (_, _) =>
        {
            foreach (CheckBox box in allChecks)
                box.IsChecked = true;
            RefreshRemoveEnabled();
        };

        var selectNoneButton = new Button
        {
            Content = "Select None",
            Foreground = ThemeColors.Neutral[13],
            FontSize = 11,
            Padding = new Thickness(8, 3),
        };
        selectNoneButton.Click += (_, _) =>
        {
            foreach (CheckBox box in allChecks)
                box.IsChecked = false;
            RefreshRemoveEnabled();
        };

        var selectionBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            Margin = new Thickness(0, 2, 0, 2),
            Children = { selectAllButton, selectNoneButton },
        };

        var scroll = new ScrollViewer
        {
            MaxHeight = 360,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content = listPanel,
        };

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 8,
            Margin = new Thickness(0, 8, 0, 0),
            Children = { removeButton, cancelButton },
        };

        var content = new StackPanel { Margin = new Thickness(16), Spacing = 6 };
        content.Children.Add(
            new TextBlock
            {
                Text = Describe(editable),
                FontSize = 12,
                Foreground = ThemeColors.Neutral[12],
                TextTrimming = TextTrimming.CharacterEllipsis,
            }
        );
        content.Children.Add(selectionBar);
        content.Children.Add(scroll);

        if (lockedCount > 0)
        {
            content.Children.Add(
                new TextBlock
                {
                    Text = lockedCount == 1
                        ? "1 selected clip is on a locked track and will not be changed."
                        : $"{lockedCount} selected clips are on locked tracks and will not be changed.",
                    FontSize = 11,
                    Foreground = ThemeColors.Warning[8],
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 6, 0, 0),
                }
            );
        }

        content.Children.Add(buttons);
        window.Content = content;
        window.Opened += (_, _) => removeButton.Focus();

        RefreshRemoveEnabled();
        return window;
    }

    private static string Describe(List<Clip> clips)
    {
        if (clips.Count == 1)
        {
            string? name = clips[0].Asset?.Name;
            return string.IsNullOrEmpty(name) ? $"{clips[0].Type}" : $"{clips[0].Type} · {name}";
        }

        string types = string.Join(", ", clips.Select(c => c.Type.ToString()).Distinct());
        return $"{types} · {clips.Count} clips";
    }

    private static TextBlock Caption(string text) =>
        new()
        {
            Text = text,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[10],
            Margin = new Thickness(0, 6, 0, 0),
        };
}
