namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SparkyEdit.PlaybackPipeline.AudioOutput;
using SparkyEdit.RecordPanel;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.Linq;

// The "test" half of Settings > Audio: a sound on the chosen speakers and a live level bar on the chosen microphone,
// so the person can hear / see that the device they picked is the one they meant.
public sealed partial class SettingsWindow
{
    /// <summary>
    /// The row under an audio device selector. Output: plays a left / right / both tone on the chosen device. Input: opens the chosen microphone and shows its level.
    /// A test only ever uses the device that is chosen in the selector above it (changes apply at once), and stops when the window closes or another page opens
    /// (<paramref name="stoppers"/>).
    /// </summary>
    private static Control MakeAudioTest(List<Action> refreshers, List<Action> stoppers, ISettingsOperations store, bool isOutput)
    {
        var button = new Button { Content = Loc.T(isOutput ? "Play test sound" : "Test microphone"), FontSize = 14, Padding = new Thickness(16, 8), HorizontalAlignment = HorizontalAlignment.Left };
        var status = new TextBlock { FontSize = 14, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap, MaxWidth = 640 };
        var meter = new AudioLevelBar { Width = 340, Height = 8, HorizontalAlignment = HorizontalAlignment.Left, IsVisible = false };

        string SavedDevice() => (isOutput ? store.Current.AudioOutputDevice : store.Current.AudioInputDevice) ?? string.Empty;

        // What a test would use right now, in words: the chosen device, or what "System default" is at the moment.
        string DeviceLabel(string saved, out bool missing)
        {
            string? systemDefault = isOutput ? AudioDeviceCatalog.DefaultOutputName() : AudioDeviceCatalog.DefaultInputName();
            string fallback = systemDefault ?? Loc.T("the system default device");
            missing = false;
            if (saved.Length == 0)
                return systemDefault == null ? Loc.T("the system default device") : Loc.F("{0} (system default)", systemDefault);

            var devices = isOutput ? AudioDeviceCatalog.ListOutputDevices() : AudioDeviceCatalog.ListInputDevices();
            if (devices.Any(d => string.Equals(d.Name, saved, StringComparison.Ordinal)))
                return saved;

            missing = true;
            return fallback;
        }

        string IdleText()
        {
            string label = DeviceLabel(SavedDevice(), out bool missing);
            if (missing)
                return Loc.F("\"{0}\" is not connected. SparkyEdit will use {1} instead.", SavedDevice(), label);
            return SavedDevice().Length == 0 ? Loc.F("System default right now: {0}", label) : string.Empty;
        }

        void ShowStatus(string text, bool error = false)
        {
            status.Foreground = error ? ThemeColors.Danger[8] : ThemeColors.Neutral[13];
            status.Text = text;
        }

        string lastDevice = SavedDevice();

        if (isOutput)
        {
            OutputTest? test = null;

            void StopTest(string? message, bool error = false)
            {
                OutputTest? t = test;
                test = null;
                t?.Dispose();
                button.Content = Loc.T("Play test sound");
                ShowStatus(message ?? IdleText(), error);
            }

            void StartTest()
            {
                StopTest(null);
                string saved = SavedDevice();
                string label = DeviceLabel(saved, out _);
                var t = new OutputTest();
                try
                {
                    t.Finished += error => Dispatcher.UIThread.Post(() =>
                    {
                        if (!ReferenceEquals(test, t))
                            return;
                        if (error == null)
                            StopTest(Loc.F("Played on {0}.", label));
                        else
                            StopTest(Loc.T("The audio device stopped: ") + error.Message, error: true);
                    });
                    test = t;
                    t.Start(saved.Length == 0 ? null : saved);
                    button.Content = Loc.T("Stop");
                    ShowStatus(Loc.F("Playing on {0}: first the left side, then the right, then both.", label));
                }
                catch (Exception ex)
                {
                    test = null;
                    t.Dispose();
                    button.Content = Loc.T("Play test sound");
                    ShowStatus(Loc.F("Could not open {0}: {1}", label, ex.Message), error: true);
                }
            }

            button.Click += (_, _) =>
            {
                if (test != null)
                    StopTest(null);
                else
                    StartTest();
            };

            stoppers.Add(() =>
            {
                if (test != null)
                    StopTest(null);
            });

            refreshers.Add(() =>
            {
                string now = SavedDevice();
                if (string.Equals(now, lastDevice, StringComparison.Ordinal))
                    return;
                lastDevice = now;
                // do not start a sound by surprise on the new device: stop, and let the person press the button
                StopTest(test != null ? Loc.T("The device changed. Press the button to test the new one.") : null);
            });

            ShowStatus(IdleText());
            return new StackPanel { Spacing = 6, Children = { button, status } };
        }

        // ---- input ----
        MicRecorder? mic = null;
        DispatcherTimer? timer = null;
        DateTime startedAt = DateTime.UtcNow;
        bool heard = false;
        bool warned = false;
        string micLabel = string.Empty;

        void StopMic(string? message, bool error = false)
        {
            timer?.Stop();
            timer = null;
            MicRecorder? m = mic;
            mic = null;
            if (m != null)
            {
                try { m.Stop(); } // the Stopped event below disposes it once the device is really closed
                catch { m.Dispose(); }
            }
            meter.Reset();
            meter.IsVisible = false;
            button.Content = Loc.T("Test microphone");
            ShowStatus(message ?? IdleText(), error);
        }

        void Tick()
        {
            MicRecorder? m = mic;
            if (m == null)
                return;

            float peak = 0f;
            foreach (float p in m.TakePeaks())
                peak = MathF.Max(peak, p);
            meter.Push(peak);

            if (peak >= 0.01f && !heard) // louder than -40 dB: something is coming in
            {
                heard = true;
                ShowStatus(Loc.F("Hearing sound from {0}. This microphone works.", micLabel));
            }
            else if (!heard && !warned && (DateTime.UtcNow - startedAt).TotalSeconds >= 3)
            {
                warned = true;
                ShowStatus(Loc.F("No sound yet from {0}. Speak or tap the microphone; if the bar stays flat, pick another input above or check that it is not muted.", micLabel), error: true);
            }
        }

        void StartMic()
        {
            StopMic(null);
            string saved = SavedDevice();
            micLabel = DeviceLabel(saved, out _);
            var m = new MicRecorder();
            try
            {
                m.Stopped += error => Dispatcher.UIThread.Post(() =>
                {
                    bool current = ReferenceEquals(mic, m);
                    if (current)
                        mic = null; // it is already closed: StopMic then only resets the controls
                    m.Dispose();
                    if (current)
                        StopMic(error == null ? null : Loc.F("The microphone stopped: {0}", error.Message), error: error != null);
                });
                m.Start(null, record: false); // null = the device saved in the settings, which is the one chosen above
                mic = m;
                heard = false;
                warned = false;
                startedAt = DateTime.UtcNow;
                meter.Reset();
                meter.IsVisible = true;
                button.Content = Loc.T("Stop");
                ShowStatus(Loc.F("Listening on {0} ({1} ch, {2:0.#} kHz). Speak into the microphone.", micLabel, m.Channels, m.SampleRate / 1000.0));

                timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
                timer.Tick += (_, _) => Tick();
                timer.Start();
            }
            catch (Exception ex)
            {
                mic = null;
                m.Dispose();
                meter.IsVisible = false;
                button.Content = Loc.T("Test microphone");
                ShowStatus(Loc.F("Could not open {0}: {1} (Windows Settings > Privacy > Microphone must allow desktop apps.)", micLabel, ex.Message), error: true);
            }
        }

        button.Click += (_, _) =>
        {
            if (mic != null)
                StopMic(null);
            else
                StartMic();
        };

        stoppers.Add(() =>
        {
            if (mic != null)
                StopMic(null);
        });

        refreshers.Add(() =>
        {
            string now = SavedDevice();
            if (string.Equals(now, lastDevice, StringComparison.Ordinal))
                return;
            lastDevice = now;
            // a running level test follows the selector, so the person can go through the microphones and watch the bar
            if (mic != null)
                StartMic();
            else
                ShowStatus(IdleText());
        });

        ShowStatus(IdleText());
        return new StackPanel { Spacing = 6, Children = { button, meter, status } };
    }

    /// <summary>The selector with its test row below it.</summary>
    private static Control WithAudioTest(Control selector, Control test) =>
        new StackPanel { Spacing = 8, Children = { selector, test } };

    /// <summary>A level bar: the peak (in dB, -60 .. 0) with a slow fall, red at the top.</summary>
    private sealed class AudioLevelBar : Control
    {
        private float _level;
        private bool _clip;

        public void Push(float peak)
        {
            float db = peak <= 1e-6f ? -60f : 20f * MathF.Log10(peak);
            float v = Math.Clamp((db + 60f) / 60f, 0f, 1f);
            _level = MathF.Max(v, _level * 0.88f);
            _clip = peak >= 0.99f || (_clip && v > 0.95f);
            InvalidateVisual();
        }

        public void Reset()
        {
            _level = 0f;
            _clip = false;
            InvalidateVisual();
        }

        public override void Render(DrawingContext context)
        {
            Rect all = new(Bounds.Size);
            context.DrawRectangle(ThemeColors.Neutral[3], null, all, 3, 3);
            if (_level > 0.001f)
                context.DrawRectangle(_clip ? ThemeColors.Danger[8] : ThemeColors.Success[8], null, new Rect(0, 0, all.Width * _level, all.Height), 3, 3);
        }
    }
}
