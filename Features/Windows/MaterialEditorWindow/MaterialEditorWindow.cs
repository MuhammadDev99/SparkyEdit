namespace SparkyEdit.Features;

using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using SparkyEdit.AssetPanel;
using SparkyEdit.Themes;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;

/// <summary>Fast software GGX-shaded sphere preview renderer for <see cref="MaterialAsset"/> thumbnails and editor preview.</summary>
public static class PbrSphereThumbnail
{
    private sealed record CachedMap(int W, int H, byte[] Rgba);
    private static readonly Dictionary<(string Path, DateTime Mtime), CachedMap?> MapCache = [];

    private static CachedMap? LoadMap(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;
        DateTime mtime;
        try { mtime = File.GetLastWriteTimeUtc(path); }
        catch { return null; }
        var key = (path, mtime);
        if (MapCache.TryGetValue(key, out CachedMap? cached))
            return cached;

        try
        {
            using var decoded = SkiaSharp.SKBitmap.Decode(path);
            if (decoded == null || decoded.Width <= 0 || decoded.Height <= 0)
            {
                MapCache[key] = null;
                return null;
            }
            int tw = Math.Min(decoded.Width, 256);
            int th = Math.Min(decoded.Height, 256);
            using var resized = (decoded.Width == tw && decoded.Height == th && decoded.ColorType == SkiaSharp.SKColorType.Rgba8888)
                ? null
                : decoded.Resize(new SkiaSharp.SKImageInfo(tw, th, SkiaSharp.SKColorType.Rgba8888, SkiaSharp.SKAlphaType.Unpremul), new SkiaSharp.SKSamplingOptions(SkiaSharp.SKFilterMode.Linear, SkiaSharp.SKMipmapMode.Linear));
            SkiaSharp.SKBitmap src = resized ?? decoded;
            byte[] bytes = new byte[src.Width * src.Height * 4];
            Marshal.Copy(src.GetPixels(), bytes, 0, bytes.Length);
            var map = new CachedMap(src.Width, src.Height, bytes);
            MapCache[key] = map;
            return map;
        }
        catch
        {
            MapCache[key] = null;
            return null;
        }
    }

    private static (float r, float g, float b, float a) SampleMap(CachedMap map, float u, float v, bool srgb)
    {
        float fu = u - MathF.Floor(u);
        float fv = v - MathF.Floor(v);
        float fx = fu * map.W - 0.5f;
        float fy = fv * map.H - 0.5f;
        float flx = MathF.Floor(fx);
        float fly = MathF.Floor(fy);
        int x0 = ((int)flx % map.W + map.W) % map.W;
        int y0 = ((int)fly % map.H + map.H) % map.H;
        int x1 = (x0 + 1) % map.W;
        int y1 = (y0 + 1) % map.H;
        float tx = fx - flx;
        float ty = fy - fly;
        float w00 = (1f - tx) * (1f - ty);
        float w10 = tx * (1f - ty);
        float w01 = (1f - tx) * ty;
        float w11 = tx * ty;

        int i00 = (y0 * map.W + x0) * 4;
        int i10 = (y0 * map.W + x1) * 4;
        int i01 = (y1 * map.W + x0) * 4;
        int i11 = (y1 * map.W + x1) * 4;

        const float inv255 = 1f / 255f;
        float r = (map.Rgba[i00] * w00 + map.Rgba[i10] * w10 + map.Rgba[i01] * w01 + map.Rgba[i11] * w11) * inv255;
        float g = (map.Rgba[i00 + 1] * w00 + map.Rgba[i10 + 1] * w10 + map.Rgba[i01 + 1] * w01 + map.Rgba[i11 + 1] * w11) * inv255;
        float b = (map.Rgba[i00 + 2] * w00 + map.Rgba[i10 + 2] * w10 + map.Rgba[i01 + 2] * w01 + map.Rgba[i11 + 2] * w11) * inv255;
        float a = (map.Rgba[i00 + 3] * w00 + map.Rgba[i10 + 3] * w10 + map.Rgba[i01 + 3] * w01 + map.Rgba[i11 + 3] * w11) * inv255;
        if (srgb)
        {
            static float Lin(float c) => c <= 0.04045f ? c / 12.92f : MathF.Pow((c + 0.055f) / 1.055f, 2.4f);
            r = Lin(r); g = Lin(g); b = Lin(b);
        }
        return (r, g, b, a);
    }

    public static WriteableBitmap Render(MaterialAsset mat, int size = 160)
    {
        var bmp = new WriteableBitmap(new PixelSize(size, size), new Avalonia.Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using ILockedFramebuffer fb = bmp.Lock();
        byte[] buf = new byte[size * size * 4];

        Vector3 baseCol = SrgbToLinear(mat.BaseColor);
        Vector3 emissiveBase = SrgbToLinear(mat.EmissiveColor) * (float)Math.Max(0.0, mat.EmissiveStrength);
        float metallicBase = (float)Math.Clamp(mat.Metallic, 0.0, 1.0);
        float roughnessBase = (float)Math.Clamp(mat.Roughness, 0.04, 1.0);
        float opacityBase = (float)Math.Clamp(mat.Opacity, 0.0, 1.0);
        float tiling = (float)Math.Clamp(mat.UvTiling, 0.05, 50.0);

        CachedMap? albedoMap = LoadMap(mat.AlbedoMapPath);
        CachedMap? metallicMap = LoadMap(mat.MetallicMapPath);
        CachedMap? roughnessMap = LoadMap(mat.RoughnessMapPath);
        CachedMap? opacityMap = LoadMap(mat.OpacityMapPath);
        CachedMap? emissiveMap = LoadMap(mat.EmissiveMapPath);

        Vector3 lightDir = Vector3.Normalize(new Vector3(-0.55f, 0.65f, 0.52f));
        Vector3 lightCol = new(3.4f, 3.3f, 3.15f);
        Vector3 fillDir = Vector3.Normalize(new Vector3(0.65f, -0.20f, 0.50f));
        Vector3 fillCol = new(1.1f, 1.2f, 1.35f);
        Vector3 viewDir = new(0f, 0f, 1f);
        Vector3 halfVec = Vector3.Normalize(lightDir + viewDir);
        Vector3 fillHalf = Vector3.Normalize(fillDir + viewDir);

        float radius = size * 0.43f;
        float cx = (size - 1) * 0.5f;
        float cy = (size - 1) * 0.5f;

        for (int y = 0; y < size; y++)
        {
            float ny = -(y - cy) / radius;
            for (int x = 0; x < size; x++)
            {
                float nx = (x - cx) / radius;
                float r2 = nx * nx + ny * ny;
                int idx = (y * size + x) * 4;
                if (r2 > 1.0f)
                {
                    buf[idx] = 0;
                    buf[idx + 1] = 0;
                    buf[idx + 2] = 0;
                    buf[idx + 3] = 0;
                    continue;
                }

                float nz = MathF.Sqrt(MathF.Max(0f, 1f - r2));
                Vector3 n = new(nx, ny, nz);
                float edgeAlpha = Math.Clamp((1f - MathF.Sqrt(r2)) * radius, 0f, 1f);

                float u = (MathF.Atan2(nx, nz) / (2f * MathF.PI) + 0.5f) * tiling;
                float v = (0.5f - MathF.Asin(Math.Clamp(ny, -1f, 1f)) / MathF.PI) * tiling;

                Vector3 pxAlbedo = baseCol;
                float pxOpacity = opacityBase;
                if (albedoMap != null)
                {
                    (float mr, float mg, float mb, float ma) = SampleMap(albedoMap, u, v, srgb: true);
                    pxAlbedo = new Vector3(mr, mg, mb);
                    pxOpacity *= ma;
                }
                float pxMetallic = metallicMap != null ? Math.Clamp(metallicBase * SampleMap(metallicMap, u, v, false).r, 0f, 1f) : metallicBase;
                float pxRoughness = roughnessMap != null ? Math.Clamp(roughnessBase * SampleMap(roughnessMap, u, v, false).r, 0.04f, 1f) : roughnessBase;
                if (opacityMap != null)
                    pxOpacity *= SampleMap(opacityMap, u, v, false).r;
                Vector3 pxEmissive = emissiveBase;
                if (emissiveMap != null)
                {
                    (float er, float eg, float eb, _) = SampleMap(emissiveMap, u, v, srgb: true);
                    pxEmissive *= new Vector3(er, eg, eb);
                }

                float a = pxRoughness * pxRoughness;
                float a2 = a * a;
                float k = (pxRoughness + 1f);
                k = k * k * 0.125f;
                Vector3 f0 = Vector3.Lerp(new Vector3(0.04f), pxAlbedo, pxMetallic);

                float ndl = Math.Max(Vector3.Dot(n, lightDir), 0f);
                float ndv = Math.Max(Vector3.Dot(n, viewDir), 0.001f);
                float ndh = Math.Max(Vector3.Dot(n, halfVec), 0f);
                float hdv = Math.Max(Vector3.Dot(halfVec, viewDir), 0f);

                float denomD = (ndh * a2 - ndh) * ndh + 1f;
                float D = a2 / MathF.Max(MathF.PI * denomD * denomD, 1e-6f);
                float G = (ndv / MathF.Max(ndv * (1f - k) + k, 1e-5f)) * (ndl / MathF.Max(ndl * (1f - k) + k, 1e-5f));
                Vector3 F = f0 + (Vector3.One - f0) * MathF.Pow(Math.Clamp(1f - hdv, 0f, 1f), 5f);
                Vector3 kD = (Vector3.One - F) * (1f - pxMetallic);
                Vector3 spec = (D * G * F) / Math.Max(4f * ndv * Math.Max(ndl, 0.001f), 0.001f);
                Vector3 direct = (kD * pxAlbedo / MathF.PI + spec) * lightCol * ndl;

                float ndl2 = Math.Max(Vector3.Dot(n, fillDir), 0f);
                if (ndl2 > 0f)
                {
                    float ndh2 = Math.Max(Vector3.Dot(n, fillHalf), 0f);
                    float hdv2 = Math.Max(Vector3.Dot(fillHalf, viewDir), 0f);
                    float denomD2 = (ndh2 * a2 - ndh2) * ndh2 + 1f;
                    float D2 = a2 / MathF.Max(MathF.PI * denomD2 * denomD2, 1e-6f);
                    float G2 = (ndv / MathF.Max(ndv * (1f - k) + k, 1e-5f)) * (ndl2 / MathF.Max(ndl2 * (1f - k) + k, 1e-5f));
                    Vector3 F2 = f0 + (Vector3.One - f0) * MathF.Pow(Math.Clamp(1f - hdv2, 0f, 1f), 5f);
                    Vector3 kD2 = (Vector3.One - F2) * (1f - pxMetallic);
                    Vector3 spec2 = (D2 * G2 * F2) / Math.Max(4f * ndv * Math.Max(ndl2, 0.001f), 0.001f);
                    direct += (kD2 * pxAlbedo / MathF.PI + spec2) * fillCol * ndl2;
                }

                Vector3 R = Vector3.Reflect(-viewDir, n);
                float hemi = Math.Clamp(R.Y * 0.5f + 0.5f, 0f, 1f);
                Vector3 env = Vector3.Lerp(new Vector3(0.42f, 0.44f, 0.48f), new Vector3(0.95f, 1.05f, 1.18f), hemi);
                Vector3 Fibl = f0 + (Vector3.Max(new Vector3(1f - pxRoughness), f0) - f0) * MathF.Pow(Math.Clamp(1f - ndv, 0f, 1f), 5f);
                Fibl = Vector3.Max(Fibl, pxAlbedo * (pxMetallic * 0.65f));
                Vector3 kDibl = (Vector3.One - Fibl) * (1f - pxMetallic);
                Vector3 amb = kDibl * pxAlbedo * 0.55f + Fibl * env;

                Vector3 lin = direct + amb + pxEmissive;
                // Simple Reinhard + sRGB
                lin *= 1.25f;
                lin = lin / (Vector3.One + lin * 0.25f);
                byte r = LinearToSrgbByte(lin.X);
                byte g = LinearToSrgbByte(lin.Y);
                byte b = LinearToSrgbByte(lin.Z);
                if (pxOpacity < 0.995f)
                {
                    bool chk = (((x / 8) + (y / 8)) & 1) == 0;
                    byte bg = chk ? (byte)150 : (byte)95;
                    r = (byte)Math.Round(bg * (1f - pxOpacity) + r * pxOpacity);
                    g = (byte)Math.Round(bg * (1f - pxOpacity) + g * pxOpacity);
                    b = (byte)Math.Round(bg * (1f - pxOpacity) + b * pxOpacity);
                }
                byte al = (byte)Math.Round(edgeAlpha * 255f);

                buf[idx + 0] = (byte)(b * al / 255);
                buf[idx + 1] = (byte)(g * al / 255);
                buf[idx + 2] = (byte)(r * al / 255);
                buf[idx + 3] = al;
            }
        }

        Marshal.Copy(buf, 0, fb.Address, buf.Length);
        return bmp;
    }

    private static Vector3 SrgbToLinear(uint argb)
    {
        static float Chan(byte c)
        {
            float s = c / 255f;
            return s <= 0.04045f ? s / 12.92f : MathF.Pow((s + 0.055f) / 1.055f, 2.4f);
        }
        return new Vector3(Chan((byte)((argb >> 16) & 0xFF)), Chan((byte)((argb >> 8) & 0xFF)), Chan((byte)(argb & 0xFF)));
    }

    private static byte LinearToSrgbByte(float v)
    {
        v = Math.Clamp(v, 0f, 1f);
        float s = v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1f / 2.4f) - 0.055f;
        return (byte)Math.Clamp(Math.Round(s * 255f), 0, 255);
    }
}

/// <summary>Modal/floating PBR Material editor for <see cref="MaterialAsset"/>.</summary>
public sealed class MaterialEditorWindow : Window
{
    private static readonly Dictionary<int, MaterialEditorWindow> OpenWindows = [];

    private readonly MaterialAsset _asset;
    private readonly Action? _onChanged;
    private readonly Image _preview = new() { Width = 84, Height = 84, Stretch = Stretch.Uniform };
    private readonly TextBox _nameBox;
    private readonly TextBox _baseHexBox;
    private readonly Border _baseSwatch;
    private readonly TextBox _emissiveHexBox;
    private readonly Border _emissiveSwatch;
    private Slider? _metallicSlider, _roughnessSlider, _opacitySlider, _normalSlider, _aoSlider, _emissiveStrSlider, _tilingSlider;
    private readonly Dictionary<string, TextBlock> _mapLabels = [];
    private bool _syncing;

    private MaterialEditorWindow(MaterialAsset asset, Action? onChanged)
    {
        _asset = asset;
        _onChanged = onChanged;
        Title = $"PBR Material — {asset.Name}";
        Width = 460;
        Height = 640;
        MinWidth = 420;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeColors.Neutral[1];

        _nameBox = new TextBox { Text = asset.Name, FontSize = 13, FontWeight = FontWeight.SemiBold };
        _nameBox.TextChanged += (_, _) =>
        {
            if (_syncing) return;
            string n = (_nameBox.Text ?? string.Empty).Trim();
            if (n.Length > 0)
            {
                _asset.Name = n;
                Title = $"PBR Material — {n}";
                NotifyChanged();
            }
        };

        _baseSwatch = new Border { Width = 24, Height = 20, CornerRadius = new CornerRadius(4), BorderBrush = ThemeColors.Neutral[6], BorderThickness = new Thickness(1), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) };
        ToolTip.SetTip(_baseSwatch, "Click to pick Base Color");
        _baseSwatch.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_baseSwatch).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            uint cur = _asset.BaseColor;
            SparkyEdit.EffectControlsPanel.ColorPickerWindow.Show(this, "Base Color", (byte)(cur >> 16), (byte)(cur >> 8), (byte)cur, (r, g, b, _) =>
            {
                uint argb = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
                _asset.BaseColor = argb;
                _syncing = true;
                _baseSwatch.Background = new SolidColorBrush(Color.FromUInt32(argb));
                _baseHexBox.Text = $"#{argb & 0xFFFFFF:X6}";
                _syncing = false;
                NotifyChanged();
            });
        };
        _baseHexBox = new TextBox { Width = 92, FontSize = 12 };
        _baseHexBox.TextChanged += (_, _) =>
        {
            if (_syncing) return;
            if (TryParseHex(_baseHexBox.Text, out uint c))
            {
                _asset.BaseColor = c;
                _baseSwatch.Background = new SolidColorBrush(Color.FromUInt32(c));
                NotifyChanged();
            }
        };

        _emissiveSwatch = new Border { Width = 24, Height = 20, CornerRadius = new CornerRadius(4), BorderBrush = ThemeColors.Neutral[6], BorderThickness = new Thickness(1), Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand) };
        ToolTip.SetTip(_emissiveSwatch, "Click to pick Emissive Color");
        _emissiveSwatch.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_emissiveSwatch).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            uint cur = _asset.EmissiveColor;
            SparkyEdit.EffectControlsPanel.ColorPickerWindow.Show(this, "Emissive Color", (byte)(cur >> 16), (byte)(cur >> 8), (byte)cur, (r, g, b, _) =>
            {
                uint argb = 0xFF000000u | ((uint)r << 16) | ((uint)g << 8) | b;
                _asset.EmissiveColor = argb;
                _syncing = true;
                _emissiveSwatch.Background = new SolidColorBrush(Color.FromUInt32(argb));
                _emissiveHexBox.Text = $"#{argb & 0xFFFFFF:X6}";
                _syncing = false;
                NotifyChanged();
            });
        };
        _emissiveHexBox = new TextBox { Width = 92, FontSize = 12 };
        _emissiveHexBox.TextChanged += (_, _) =>
        {
            if (_syncing) return;
            if (TryParseHex(_emissiveHexBox.Text, out uint c))
            {
                _asset.EmissiveColor = c;
                _emissiveSwatch.Background = new SolidColorBrush(Color.FromUInt32(c));
                NotifyChanged();
            }
        };

        var root = new StackPanel { Spacing = 10, Margin = new Thickness(14) };

        // Header: sphere preview + name
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12 };
        header.Children.Add(new Border
        {
            Background = ThemeColors.Neutral[2],
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(4),
            Child = _preview,
        });
        var nameCol = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        nameCol.Children.Add(new TextBlock { Text = "Material Name", FontSize = 11, Foreground = ThemeColors.Neutral[10] });
        nameCol.Children.Add(_nameBox);
        Grid.SetColumn(nameCol, 1);
        header.Children.Add(nameCol);
        root.Children.Add(header);

        // Presets
        root.Children.Add(new TextBlock { Text = "Presets", FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[11] });
        var presetsWrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (PbrMaterialPreset preset in PbrMaterialPresets.All)
        {
            PbrMaterialPreset p = preset;
            var btn = new Button
            {
                Content = p.Name,
                FontSize = 11,
                Padding = new Thickness(8, 4),
                Margin = new Thickness(0, 0, 6, 6),
            };
            btn.Click += (_, _) =>
            {
                PbrMaterialPresets.Apply(_asset, p);
                SyncControlsFromAsset();
                NotifyChanged();
            };
            presetsWrap.Children.Add(btn);
        }
        root.Children.Add(presetsWrap);

        // Colors & Sliders
        root.Children.Add(ColorRow("Base Color", _baseSwatch, _baseHexBox));
        root.Children.Add(SliderRow("Metallic", 0, 1, 0.01, out _metallicSlider, v => _asset.Metallic = v));
        root.Children.Add(SliderRow("Roughness", 0.04, 1, 0.01, out _roughnessSlider, v => _asset.Roughness = v));
        root.Children.Add(SliderRow("Opacity", 0, 1, 0.01, out _opacitySlider, v => _asset.Opacity = v));
        root.Children.Add(SliderRow("Normal Strength", 0, 2, 0.02, out _normalSlider, v => _asset.NormalStrength = v));
        root.Children.Add(SliderRow("AO Strength", 0, 1, 0.02, out _aoSlider, v => _asset.AoStrength = v));
        root.Children.Add(ColorRow("Emissive Color", _emissiveSwatch, _emissiveHexBox));
        root.Children.Add(SliderRow("Emissive Strength", 0, 10, 0.1, out _emissiveStrSlider, v => _asset.EmissiveStrength = v));
        root.Children.Add(SliderRow("UV Tiling", 0.1, 20, 0.1, out _tilingSlider, v => _asset.UvTiling = v));

        // Texture Maps
        root.Children.Add(new TextBlock { Text = "Texture Maps (Optional)", FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = ThemeColors.Neutral[11], Margin = new Thickness(0, 4, 0, 0) });
        root.Children.Add(MapRow("Albedo", () => _asset.AlbedoMapPath, p => _asset.AlbedoMapPath = p));
        root.Children.Add(MapRow("Metallic", () => _asset.MetallicMapPath, p => _asset.MetallicMapPath = p));
        root.Children.Add(MapRow("Roughness", () => _asset.RoughnessMapPath, p => _asset.RoughnessMapPath = p));
        root.Children.Add(MapRow("Opacity", () => _asset.OpacityMapPath, p => _asset.OpacityMapPath = p));
        root.Children.Add(MapRow("Normal", () => _asset.NormalMapPath, p => _asset.NormalMapPath = p));
        root.Children.Add(MapRow("AO", () => _asset.AoMapPath, p => _asset.AoMapPath = p));
        root.Children.Add(MapRow("Emissive", () => _asset.EmissiveMapPath, p => _asset.EmissiveMapPath = p));

        Content = new ScrollViewer { Content = root };
        SyncControlsFromAsset();
        Closed += (_, _) => OpenWindows.Remove(_asset.Id);
    }

    public static void Show(Window? owner, MaterialAsset asset, Action? onChanged = null)
    {
        if (OpenWindows.TryGetValue(asset.Id, out MaterialEditorWindow? existing))
        {
            existing.Activate();
            return;
        }
        var win = new MaterialEditorWindow(asset, onChanged);
        OpenWindows[asset.Id] = win;
        if (owner != null)
            win.Show(owner);
        else
            win.Show();
    }

    private Control ColorRow(string label, Border swatch, TextBox hexBox)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("125,Auto,*"), ColumnSpacing = 8 };
        g.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[13] });
        Grid.SetColumn(swatch, 1);
        g.Children.Add(swatch);
        Grid.SetColumn(hexBox, 2);
        g.Children.Add(hexBox);
        return g;
    }

    private Control SliderRow(string label, double min, double max, double step, out Slider slider, Action<double> apply)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("125,*,48"), ColumnSpacing = 8 };
        g.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[13] });
        var valText = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Right, Foreground = ThemeColors.Neutral[11] };
        slider = new Slider { Minimum = min, Maximum = max, SmallChange = step, LargeChange = step * 5 };
        Slider s = slider;
        s.PropertyChanged += (_, e) =>
        {
            if (e.Property != RangeBase.ValueProperty) return;
            valText.Text = $"{s.Value:0.00}";
            if (_syncing) return;
            apply(s.Value);
            NotifyChanged();
        };
        Grid.SetColumn(s, 1);
        Grid.SetColumn(valText, 2);
        g.Children.Add(s);
        g.Children.Add(valText);
        return g;
    }

    private Control MapRow(string label, Func<string?> getter, Action<string?> setter)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("80,*,Auto,Auto"), ColumnSpacing = 6 };
        g.Children.Add(new TextBlock { Text = label, FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Foreground = ThemeColors.Neutral[13] });
        var pathText = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = ThemeColors.Neutral[10] };
        _mapLabels[label] = pathText;
        var browse = new Button { Content = "Browse…", FontSize = 11, Padding = new Thickness(8, 3) };
        browse.Click += async (_, _) =>
        {
            IReadOnlyList<IStorageFile> files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = $"Choose {label} Map",
                AllowMultiple = false,
                FileTypeFilter = [new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp", "*.bmp"] }],
            });
            if (files.Count > 0 && files[0].TryGetLocalPath() is { } local)
            {
                setter(local);
                pathText.Text = Path.GetFileName(local);
                NotifyChanged();
            }
        };
        var clear = new Button { Content = "Clear", FontSize = 11, Padding = new Thickness(6, 3) };
        clear.Click += (_, _) =>
        {
            setter(null);
            pathText.Text = "None";
            NotifyChanged();
        };
        Grid.SetColumn(pathText, 1);
        Grid.SetColumn(browse, 2);
        Grid.SetColumn(clear, 3);
        g.Children.Add(pathText);
        g.Children.Add(browse);
        g.Children.Add(clear);
        return g;
    }

    private void SyncControlsFromAsset()
    {
        _syncing = true;
        try
        {
            _nameBox.Text = _asset.Name;
            _baseSwatch.Background = new SolidColorBrush(Color.FromUInt32(_asset.BaseColor));
            _baseHexBox.Text = $"#{_asset.BaseColor & 0xFFFFFF:X6}";
            _emissiveSwatch.Background = new SolidColorBrush(Color.FromUInt32(_asset.EmissiveColor));
            _emissiveHexBox.Text = $"#{_asset.EmissiveColor & 0xFFFFFF:X6}";
            if (_metallicSlider != null) _metallicSlider.Value = _asset.Metallic;
            if (_roughnessSlider != null) _roughnessSlider.Value = _asset.Roughness;
            if (_opacitySlider != null) _opacitySlider.Value = _asset.Opacity;
            if (_normalSlider != null) _normalSlider.Value = _asset.NormalStrength;
            if (_aoSlider != null) _aoSlider.Value = _asset.AoStrength;
            if (_emissiveStrSlider != null) _emissiveStrSlider.Value = _asset.EmissiveStrength;
            if (_tilingSlider != null) _tilingSlider.Value = _asset.UvTiling;
            UpdateMapLabel("Albedo", _asset.AlbedoMapPath);
            UpdateMapLabel("Metallic", _asset.MetallicMapPath);
            UpdateMapLabel("Roughness", _asset.RoughnessMapPath);
            UpdateMapLabel("Opacity", _asset.OpacityMapPath);
            UpdateMapLabel("Normal", _asset.NormalMapPath);
            UpdateMapLabel("AO", _asset.AoMapPath);
            UpdateMapLabel("Emissive", _asset.EmissiveMapPath);
            _preview.Source = PbrSphereThumbnail.Render(_asset, 160);
        }
        finally
        {
            _syncing = false;
        }
    }

    private void UpdateMapLabel(string key, string? path)
    {
        if (_mapLabels.TryGetValue(key, out TextBlock? lbl))
            lbl.Text = string.IsNullOrEmpty(path) ? "None" : Path.GetFileName(path);
    }

    private void NotifyChanged()
    {
        global::SparkyEdit.AssetPanel.Core.Instance.NotifyMaterialChanged(_asset);
        _preview.Source = PbrSphereThumbnail.Render(_asset, 160);
        _onChanged?.Invoke();
    }

    private static bool TryParseHex(string? text, out uint argb)
    {
        argb = 0;
        if (string.IsNullOrWhiteSpace(text))
            return false;
        string s = text.Trim().TrimStart('#');
        if (s.Length == 6 && uint.TryParse(s, System.Globalization.NumberStyles.HexNumber, null, out uint rgb))
        {
            argb = 0xFF000000u | rgb;
            return true;
        }
        return false;
    }
}
