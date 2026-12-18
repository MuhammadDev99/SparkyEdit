namespace SparkyEdit.AssetPanel;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using SparkyEdit.PlaybackPipeline.GpuRendering;
using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.Themes;
using SparkyEdit.ViewerPanel;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Threading.Tasks;

/// <summary>
/// The "Model Size..." window of an imported 3D model (asset card -> right click). Shows the model live in 3D from the front, the side and the top, with a 1 x 1 x 1 cube
/// (the built-in cube at Scale 100%: the yardstick the scene uses) and a 180 cm person (orange) in the middle of every picture, always the same size.
/// Each picture is a GPU surface (<see cref="VideoSurface"/>, the same renderer as the Scene Viewer) with a fixed orthographic camera, so everything is drawn in real time.
/// Dragging a picture moves the model (a preview only, nothing is saved), the mouse wheel changes <see cref="ModelAsset.SizeMultiplier"/> (the model grows or shrinks around the cube,
/// so a model that came in far too big or too small is matched to the cube and the person by eye), and so do the slider and the box. Right click puts the model back.
/// Changes apply at once (the viewers behind the window show them too); there is nothing to confirm. How many centimetres one cube is, is a setting of the window (100 by default).
/// The native pictures cannot have controls drawn over them, so the cube and the person are small pictures the renderer draws over the scene (<see cref="DiligentRenderer.SetHud"/>).
/// One window at a time: opening it again replaces the open one.
/// </summary>
public static class ModelSizeWindow
{
    private const int Tile = 250;                  // side of one view, pixels (Avalonia units)
    private const double MinLog = -4.0, MaxLog = 3.0;   // slider range: x0.0001 .. x1000 (the box accepts more)
    private const double CubeGap = 0.15;           // between the cube and the person, in cubes
    private const double ZoomPerNotch = 1.1;       // the size multiplier changes by this factor per notch of the mouse wheel
    private const double PersonHeightCm = 180.0;   // the person standing next to the cube
    private const double PersonShoulderCm = 48.0;  // ... as wide as the shoulders (arms included) and as deep as the chest
    private const double PersonDepthCm = 26.0;
    private const int HudCube = 0, HudPerson = 1;  // ids of the pictures the renderer draws over the scene

    private static Window? s_window;
    private static double s_cubeCm = 100.0;        // the real size of the cube's edge, in centimetres: the person is drawn against it (remembered while the app runs)

    private sealed class View
    {
        public required string Title { get; init; }
        public required Vector3 ToCamera { get; init; }               // from what the camera looks at toward the camera
        public required Vector3 Up { get; init; }                     // up in the picture
        public required bool Grounded { get; init; }                  // the cube and the person stand on the ground line (front / side), else they are centred (top)
        public required int PersonKind { get; init; }                 // 0 front, 1 side, 2 top
        public required Func<Vector3, Vector2, Vector3> ApplyDrag { get; init; }   // the model's move (model units) after a drag of (right, down) model units in this picture
        public VideoSurface Surface { get; } = new() { Width = Tile, Height = Tile, MoveCursor = true, PublishesFrames = false };
        public bool Dirty = true;
        public readonly List<RenderItem> Items = [];
        public string HudKey = string.Empty;
        public byte[] CubePixels = [], PersonPixels = [];
        public int CubeSide, PersonW, PersonH;
    }

    public static void Show(Window? owner, ModelAsset model)
    {
        ArgumentNullException.ThrowIfNull(model);
        s_window?.Close();

        var window = new Window
        {
            Title = $"Model Size - {model.Name}",
            Width = 3 * Tile + 2 * 12 + 2 * 16,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeColors.Neutral[2],
            RequestedThemeVariant = global::SparkyEdit.Features.ThemeService.CurrentVariant,
        };

        // The cameras: what is right and what is up in each picture, in the world (X right, Y up, Z toward the viewer)
        //   Front: looks along -Z (right = +X)   Side: looks along -X from the +X side (right = -Z)   Top: looks down (right = +X, up in the picture = -Z)
        View[] views =
        [
            new() { Title = "Front", ToCamera = Vector3.UnitZ, Up = Vector3.UnitY, Grounded = true, PersonKind = 0, ApplyDrag = (p, d) => new Vector3(p.X + d.X, p.Y - d.Y, p.Z) },
            new() { Title = "Side", ToCamera = Vector3.UnitX, Up = Vector3.UnitY, Grounded = true, PersonKind = 1, ApplyDrag = (p, d) => new Vector3(p.X, p.Y - d.Y, p.Z - d.X) },
            new() { Title = "Top", ToCamera = Vector3.UnitY, Up = -Vector3.UnitZ, Grounded = false, PersonKind = 2, ApplyDrag = (p, d) => new Vector3(p.X + d.X, p.Y, p.Z + d.Y) },
        ];

        var status = new TextBlock { Text = "Loading the model…", FontSize = 11, Foreground = ThemeColors.Neutral[9] };
        var info = new TextBlock { FontSize = 12, Foreground = ThemeColors.Neutral[13], TextWrapping = TextWrapping.Wrap };
        var box = new TextBox { Width = 100, Foreground = ThemeColors.Neutral[14] };
        var cubeBox = new TextBox { Width = 80, Foreground = ThemeColors.Neutral[14] };
        var slider = new Slider { Minimum = MinLog, Maximum = MaxLog, TickFrequency = 1, IsSnapToTickEnabled = false, HorizontalAlignment = HorizontalAlignment.Stretch };

        ModelData? data = null;
        bool updating = false;

        // The model's move from its default place (its bottom centre / centre on the middle of the pictures), in model units: dragging a picture changes it; it is never saved.
        Vector3 pan = Vector3.Zero;

        var tiles = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12 };
        foreach (View view in views)
        {
            tiles.Children.Add(new StackPanel
            {
                Spacing = 4,
                Children =
                {
                    new TextBlock { Text = view.Title, FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[13] },
                    view.Surface,
                },
            });

            View self = view;
            view.Surface.StateChanged += () =>
            {
                self.Dirty = true;
                if (self.Surface.State == SurfaceState.Failed)
                    status.Text = "The 3D view could not start: " + (self.Surface.FailureReason ?? "unknown error");
            };
        }

        void MarkAll()
        {
            foreach (View view in views)
                view.Dirty = true;
        }

        // ---- the size, in one place: model.SizeMultiplier; everything else is drawn from it ----

        void Layout()
        {
            if (data != null)
            {
                Vector3 size = data.Size * (float)model.SizeMultiplier;   // in cubes
                double longest = Math.Max(size.X, Math.Max(size.Y, size.Z));
                info.Text = $"{Format(size.X)} wide  x  {Format(size.Y)} tall  x  {Format(size.Z)} deep   (in cubes; the longest side is {Format(longest)})";
            }
            MarkAll();
        }

        // One frame of one view; false when it could not be drawn yet (the surface has no window / renderer yet)
        bool Draw(View view)
        {
            ModelData? model3d = data;
            if (model3d == null || view.Surface.State != SurfaceState.Ready)
                return false;

            (int pw, int ph) = view.Surface.PixelSize;
            if (pw <= 0 || ph <= 0)
                return false;

            if (!DiligentRenderer.ModelSupported || !DiligentRenderer.SceneViewSupported)
            {
                status.Text = "The 3D view needs the mesh renderer: rebuild SceneRenderer.dll (python BuildDlls.py --only renderer).";
                return true;
            }

            double mult = model.SizeMultiplier;
            double cubeCm = s_cubeCm;
            double ppc = PixelsPerCube(ph, cubeCm);                                  // device pixels per cube: the same in every view, whatever the model does

            // The cube and the person, side by side, in the middle of the picture (standing on one ground line, or centred in the top view)
            int cube = Math.Max((int)Math.Round(ppc), 3);
            double across = view.PersonKind == 1 ? PersonDepthCm : PersonShoulderCm, up = view.PersonKind == 2 ? PersonDepthCm : PersonHeightCm;
            int personW = Math.Max((int)Math.Round(across / cubeCm * ppc), 2);
            int personH = Math.Max((int)Math.Round(up / cubeCm * ppc), 2);
            int gap = Math.Max((int)Math.Round(CubeGap * ppc), 1);
            int groupLeft = (pw - (cube + gap + personW)) / 2;
            int groundY = ph / 2 + Math.Max(cube, personH) / 2;
            int cubeTop = view.Grounded ? groundY - cube : ph / 2 - cube / 2;
            int personTop = view.Grounded ? groundY - personH : ph / 2 - personH / 2;

            string key = $"{pw}x{ph}/{cubeCm.ToString("R", CultureInfo.InvariantCulture)}";
            if (key != view.HudKey)
            {
                view.CubePixels = CubePicture(cube, Math.Max(1, (int)Math.Round(pw / (double)Tile)) * 2);
                view.PersonPixels = PersonPicture(view.PersonKind, personW, personH);
                view.CubeSide = cube;
                view.PersonW = personW;
                view.PersonH = personH;
                view.HudKey = key;
            }

            // The camera looks at the point that puts the world's origin (the model's bottom centre) on the ground line of the cube
            Vector3 size = model3d.Size * (float)mult;
            double radius = model3d.Radius * mult;
            Vector3 centre = new(pan.X * (float)mult, size.Y / 2f + pan.Y * (float)mult, pan.Z * (float)mult);   // the model's centre in the world
            double reach = radius + centre.Length() + Math.Abs(groundY - ph / 2.0) / ppc;
            double dist = 2.0 * reach + 50.0;

            Vector3 target = view.Grounded ? new Vector3(0f, (float)((groundY - ph / 2.0) / ppc), 0f) : Vector3.Zero;
            Vector3 eye = target + view.ToCamera * (float)dist;
            Matrix4x4 viewProjection = Matrix4x4.CreateLookAt(eye, target, view.Up)
                * Matrix4x4.CreateOrthographic((float)(pw / ppc), (float)(ph / ppc), 0.01f, (float)(2.0 * dist + 10.0));

            // The model is uploaded centred and fitted to a sphere of diameter 1: this scales it back to its size in cubes and puts it in place
            Matrix4x4 world = Matrix4x4.CreateScale((float)(2.0 * radius)) * Matrix4x4.CreateTranslation(centre);
            var layer = new RenderLayer(Source: default, Model: world, Opacity: 1f, Order: 0, SourceWidth: 1, SourceHeight: 1, MeshWorld: world, InScene3D: true);
            view.Items.Clear();
            view.Items.Add(new RenderItem(layer, default, null, model3d, model.TextureFilter));

            // The key light shines from the same side as in the old flat pictures: over the left shoulder of the viewer
            Vector3 right = Vector3.Normalize(Vector3.Cross(-view.ToCamera, view.Up));
            Vector3 toLight = Vector3.Normalize(view.ToCamera * 0.62f - right * 0.45f + view.Up * 0.65f);
            var environment = new SceneEnvironment(ViewportProjection.Orthographic, new Vector3(SceneSettings.Ambient),
                [new SceneLight(SceneLightType.Directional, toLight, Vector3.One, (float)ScenePolicy.KeyLightIntensity)]);

            Vector3 clear = new(0.05f, 0.05f, 0.05f);
            return view.Surface.WithRenderer(r =>
            {
                r.SetViewCamera(viewProjection, eye, clear);
                r.SetHud(HudCube, view.CubePixels, view.CubeSide, view.CubeSide, groupLeft, cubeTop);
                r.SetHud(HudPerson, view.PersonPixels, view.PersonW, view.PersonH, groupLeft + cube + gap, personTop);
                r.RenderWorld(view.Items, environment);
            });
        }

        void OnFrame(TimeSpan _)
        {
            if (!ReferenceEquals(s_window, window))
                return;   // closed (or replaced): the loop ends

            foreach (View view in views)
            {
                if (!view.Dirty)
                    continue;
                view.Dirty = false;
                try
                {
                    if (!Draw(view))
                        view.Dirty = true;   // not ready yet: again next frame
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    status.Text = "The model could not be drawn: " + ex.Message;
                }
            }

            window.RequestAnimationFrame(OnFrame);
        }

        void Sync()
        {
            updating = true;
            double mult = model.SizeMultiplier;
            box.Text = mult.ToString("G4", CultureInfo.InvariantCulture);
            cubeBox.Text = s_cubeCm.ToString("G6", CultureInfo.InvariantCulture);
            slider.Value = Math.Clamp(Math.Log10(Math.Max(mult, 1e-9)), MinLog, MaxLog);
            updating = false;
            Layout();
        }

        void Set(double value)
        {
            if (!double.IsFinite(value) || value <= 0.0)
            {
                Sync();
                return;
            }

            value = Math.Clamp(value, 1e-6, 1e6);
            if (value != model.SizeMultiplier)
            {
                model.SizeMultiplier = value;
                Core.Instance.NotifyModelSizeChanged(model);   // unsaved + the viewers redraw
            }
            Sync();
        }

        slider.PropertyChanged += (_, e) =>
        {
            if (updating || e.Property != Avalonia.Controls.Primitives.RangeBase.ValueProperty)
                return;

            double value = Math.Pow(10.0, slider.Value);
            // Three significant digits: a slider position is never an exact number, so the box shows a round one
            value = double.Parse(value.ToString("G3", CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
            if (value != model.SizeMultiplier)
            {
                model.SizeMultiplier = value;
                Core.Instance.NotifyModelSizeChanged(model);
            }

            updating = true;
            box.Text = value.ToString("G4", CultureInfo.InvariantCulture);
            updating = false;
            Layout();
        };

        void ApplyText()
        {
            if (double.TryParse(box.Text?.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
                Set(value);
            else
                Sync();
        }

        box.LostFocus += (_, _) => ApplyText();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ApplyText();
                e.Handled = true;
            }
        };

        void ApplyCube()
        {
            if (double.TryParse(cubeBox.Text?.Trim().Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double value) && double.IsFinite(value) && value > 0.0)
                s_cubeCm = Math.Clamp(value, 0.1, 1e6);
            Sync();
        }

        cubeBox.LostFocus += (_, _) => ApplyCube();
        cubeBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                ApplyCube();
                e.Handled = true;
            }
        };

        // Mouse (read from the native windows by VideoSurface): drag a picture to move the model (preview only), wheel to change the size multiplier, right click to put the model back
        foreach (View view in views)
        {
            View self = view;
            bool dragging = false;
            float lastX = 0f, lastY = 0f;

            view.Surface.OnPress = p =>
            {
                dragging = true;
                lastX = p.X;
                lastY = p.Y;
                return true;   // take the mouse until the button is released
            };
            view.Surface.OnMove = p =>
            {
                if (!dragging || data == null)
                    return;

                (_, int ph) = self.Surface.PixelSize;
                double unit = PixelsPerCube(ph, s_cubeCm) * model.SizeMultiplier;   // device pixels per model unit
                if (!(unit > 0.0))
                    return;

                pan = self.ApplyDrag(pan, new Vector2((float)((p.X - lastX) / unit), (float)((p.Y - lastY) / unit)));
                lastX = p.X;
                lastY = p.Y;
                MarkAll();
            };
            view.Surface.OnRelease = _ => dragging = false;
            view.Surface.OnCaptureLost = () => dragging = false;
            view.Surface.OnWheel = (notches, _) =>
            {
                if (notches != 0f)
                    Set(model.SizeMultiplier * Math.Pow(ZoomPerNotch, notches));   // the model grows / shrinks around the cube
            };
            view.Surface.OnButton = (button, down, _) =>
            {
                if (button == 1 && down)
                {
                    pan = Vector3.Zero;
                    MarkAll();
                }
            };
        }

        Button Preset(string text, string tip, Action action)
        {
            var button = new Button { Content = text, Foreground = ThemeColors.Neutral[14], Padding = new Thickness(8, 3) };
            ToolTip.SetTip(button, tip);
            button.Click += (_, _) => action();
            return button;
        }

        var presets = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        presets.Children.Add(Preset("1", "The size the file gives", () => Set(1.0)));
        presets.Children.Add(Preset("0.01", "The file is in centimetres", () => Set(0.01)));
        presets.Children.Add(Preset("0.001", "The file is in millimetres", () => Set(0.001)));
        presets.Children.Add(Preset("Longest side = 1 cube", "Sizes the model so its longest side is as long as the cube's edge", () =>
        {
            if (data == null)
                return;
            Vector3 s = data.Size;
            float longest = Math.Max(s.X, Math.Max(s.Y, s.Z));
            if (longest > 1e-9f)
                Set(1.0 / longest);
        }));

        var sliderRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        sliderRow.Children.Add(new TextBlock { Text = "Size multiplier", VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[14] });
        Grid.SetColumn(slider, 1);
        sliderRow.Children.Add(slider);
        Grid.SetColumn(box, 2);
        sliderRow.Children.Add(box);

        var personRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        personRow.Children.Add(new TextBlock { Text = $"The orange person is {PersonHeightCm:0} cm tall.", VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[14] });
        personRow.Children.Add(new TextBlock { Text = "1 cube =", VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[14] });
        personRow.Children.Add(cubeBox);
        personRow.Children.Add(new TextBlock { Text = "cm", VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[14] });

        var done = new Button { Content = "Done", Foreground = ThemeColors.Neutral[14], MinWidth = 80, IsDefault = true, IsCancel = true, HorizontalContentAlignment = HorizontalAlignment.Center };
        done.Click += (_, _) => window.Close();

        var content = new StackPanel { Margin = new Thickness(16), Spacing = 8 };
        content.Children.Add(new TextBlock
        {
            Text = "The square is a 1 x 1 x 1 cube: the built-in cube at Scale 100%, with a 180 cm person next to it. Scroll over a picture (or use the slider) until the model is as big next to them as it should be; drag to look around (right click: back).",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Foreground = ThemeColors.Neutral[9],
        });
        content.Children.Add(tiles);
        content.Children.Add(info);
        content.Children.Add(sliderRow);
        content.Children.Add(presets);
        content.Children.Add(personRow);
        content.Children.Add(status);
        content.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { done } });

        window.Content = content;
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.Close();
                e.Handled = true;
            }
        };
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(s_window, window))
                s_window = null;
        };

        s_window = window;
        Sync();

        // Not modal: the viewer stays usable, so the change can be judged in the scene while the window is open
        if (owner != null)
            window.Show(owner);
        else
            window.Show();

        window.RequestAnimationFrame(OnFrame);
        _ = LoadAsync();

        // Reads the model off the UI thread (a big model takes a moment); it is drawn by the GPU afterwards
        async Task LoadAsync()
        {
            try
            {
                (ModelData? loaded, string? error) = await Task.Run(() =>
                {
                    ModelData? result = ModelImporter.TryLoad(model, out string? message);
                    return (result, message);
                });

                if (!ReferenceEquals(s_window, window))
                    return;   // closed (or replaced) while loading

                if (loaded == null)
                {
                    status.Text = error ?? "The 3D model file is missing.";
                    return;
                }

                data = loaded;
                status.Text = string.Empty;
                Layout();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                status.Text = "The model could not be read: " + ex.Message;
            }
        }
    }

    /// <summary>Device pixels per cube: a sixth of a picture, or less when the person would not fit. The same in every view and for every size of the model.</summary>
    private static double PixelsPerCube(int pictureHeight, double cubeCm)
    {
        double personCubes = PersonHeightCm / cubeCm;
        return Math.Max(Math.Min(pictureHeight / 6.0, 0.8 * pictureHeight / Math.Max(personCubes, 1.0)), 1e-3);
    }

    /// <summary>The cube as a small picture (BGRA, straight alpha): a pale square with a blue edge.</summary>
    private static byte[] CubePicture(int side, int border)
    {
        byte[] pixels = new byte[side * side * 4];
        for (int y = 0; y < side; y++)
        {
            for (int x = 0; x < side; x++)
            {
                bool edge = x < border || y < border || x >= side - border || y >= side - border;
                int o = (y * side + x) * 4;
                if (edge)
                {
                    pixels[o] = 255; pixels[o + 1] = 166; pixels[o + 2] = 77; pixels[o + 3] = 255;   // B G R A: a light blue
                }
                else
                {
                    pixels[o] = 255; pixels[o + 1] = 255; pixels[o + 2] = 255; pixels[o + 3] = 70;
                }
            }
        }
        return pixels;
    }

    /// <summary>The person as a picture (BGRA, straight alpha) of <paramref name="width"/> x <paramref name="height"/> pixels: orange, with a paler head. 3 x 3 samples per pixel for smooth edges.</summary>
    private static byte[] PersonPicture(int kind, int width, int height)
    {
        byte[] pixels = new byte[width * height * 4];
        double cmX = kind == 1 ? PersonDepthCm : PersonShoulderCm;
        double cmY = kind == 2 ? PersonDepthCm : PersonHeightCm;

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int hits = 0, heads = 0;
                for (int sy = 0; sy < 3; sy++)
                {
                    for (int sx = 0; sx < 3; sx++)
                    {
                        int part = PersonPart(kind, (x + (sx + 0.5) / 3.0) / width * cmX, (y + (sy + 0.5) / 3.0) / height * cmY);
                        if (part != 0)
                            hits++;
                        if (part == 2)
                            heads++;
                    }
                }

                if (hits == 0)
                    continue;

                bool head = heads * 2 > hits;
                int o = (y * width + x) * 4;
                pixels[o] = head ? (byte)170 : (byte)60;        // B
                pixels[o + 1] = head ? (byte)205 : (byte)146;   // G
                pixels[o + 2] = 255;                            // R
                pixels[o + 3] = (byte)(hits * 235 / 9);
            }
        }
        return pixels;
    }

    /// <summary>0 = outside the person, 1 = the body, 2 = the head. (cmX, cmY) is measured from the top left of the picture, in centimetres.</summary>
    private static int PersonPart(int kind, double cmX, double cmY)
    {
        static bool Circle(double x, double y, double cx, double cy, double r) => (x - cx) * (x - cx) + (y - cy) * (y - cy) <= r * r;
        static bool Box(double x, double y, double x0, double x1, double y0, double y1) => x >= x0 && x <= x1 && y >= y0 && y <= y1;

        switch (kind)
        {
            case 0:   // front: head, torso, two arms, two legs
                if (Circle(cmX, cmY, 24, 11, 11))
                    return 2;
                return Box(cmX, cmY, 10, 38, 24, 92) || Box(cmX, cmY, 1, 9, 26, 88) || Box(cmX, cmY, 39, 47, 26, 88) || Box(cmX, cmY, 11, 23, 90, 180) || Box(cmX, cmY, 25, 37, 90, 180) ? 1 : 0;
            case 1:   // side: head, torso, an arm, the legs together
                if (Circle(cmX, cmY, 13, 11, 11))
                    return 2;
                return Box(cmX, cmY, 5, 21, 24, 92) || Box(cmX, cmY, 6, 20, 90, 180) ? 1 : 0;
            default:  // top: the shoulders as an ellipse, the head in the middle
                if (Circle(cmX, cmY, 24, 13, 9))
                    return 2;
                double ex = (cmX - 24) / 24, ey = (cmY - 13) / 13;
                return ex * ex + ey * ey <= 1.0 ? 1 : 0;
        }
    }

    /// <summary>A size in cubes with about three significant digits.</summary>
    private static string Format(double value) => value >= 100 ? value.ToString("0", CultureInfo.InvariantCulture) : value >= 10 ? value.ToString("0.#", CultureInfo.InvariantCulture) : value.ToString("0.##", CultureInfo.InvariantCulture);
}
