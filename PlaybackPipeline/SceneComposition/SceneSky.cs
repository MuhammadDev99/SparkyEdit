namespace SparkyEdit.PlaybackPipeline.SceneComposition;

using System;
using System.Collections.Generic;
using System.Numerics;

/// <summary>
/// The raw values of a Sky clip's "Sky" effect at one frame (what the user keyframes). Everything here is plain numbers; <see cref="SceneSky.Bake"/> turns them into colours,
/// directions and lights. Units: hours, degrees, percent (0..100) unless the name says otherwise.
/// </summary>
public readonly record struct SkySettings(
    double TimeOfDay,        // hours, wraps every 24: 0 = midnight, 12 = noon
    double Latitude,         // -90..90: how high the sun climbs at noon
    double SunTilt,          // -23.4..23.4: the season (sun declination). 0 = equinox, + = summer in the north
    double Haze,             // 0..100
    double CloudCoverage,    // 0..100
    double CloudDensity,     // 0..100
    double CloudSpeed,       // clouds' drift, percent of the default speed (can be negative)
    double Stars,            // 0..100
    bool Moon,
    double MoonPhase,        // 0..100: 0 = new, 50 = full, 100 = new again
    double FogDensity,       // 0..100
    bool FogAuto,            // true: the fog takes the colour of the horizon
    Vector3 FogColor,        // display space 0..1 (only when FogAuto is off)
    double Rain,             // 0..100
    double Snow,             // 0..100
    double Wind,             // -100..100: slants the rain / snow and pushes the clouds
    double Lightning,        // 0..100: how often a storm flashes
    bool LightScene,         // the sky lights the scene (sun / moon direction, colour, ambient)
    double LightIntensity,   // percent
    double Exposure);        // percent: brightness of the drawn sky

/// <summary>
/// The sky of one frame, ready for the renderer: the baked palette, the sun and moon in WORLD space (X right, Y up, Z toward the viewer; north is -Z, east is +X), the weather,
/// the light the sky throws on the scene and, once <see cref="WithView"/> was called, the world directions of the picture's corners so the renderer can find the ray of every pixel.
/// Renderer-agnostic like <see cref="SceneEnvironment"/>.
/// </summary>
public sealed record SceneSky
{
    /// <summary>Floats <see cref="Pack"/> writes: 14 float4 (see Native/SceneRenderer/Shaders/SkyShaders.h for what each one holds).</summary>
    public const int PackedFloats = 14 * 4;

    public SkySettings Settings { get; init; }

    /// <summary>Seconds since the clip started: clouds drift, rain falls and lightning flashes by it, so a scrubbed or exported frame is always the same.</summary>
    public double TimeSeconds { get; init; }

    /// <summary>Direction TOWARD the sun / moon, world space, unit length.</summary>
    public Vector3 SunDirection { get; init; }
    public Vector3 MoonDirection { get; init; }

    /// <summary>Sun elevation in degrees (negative = below the horizon).</summary>
    public double SunElevation { get; init; }

    public Vector3 SunColor { get; init; }
    public Vector3 Zenith { get; init; }
    public Vector3 Horizon { get; init; }
    public Vector3 CloudLit { get; init; }
    public Vector3 CloudShade { get; init; }
    public Vector3 FogColor { get; init; }
    public float StarLevel { get; init; }
    public float MoonLevel { get; init; }
    public float Overcast { get; init; }
    public float LightningFlash { get; init; }

    /// <summary>The ambient level the sky asks for (replaces the Scene Settings ambient while a sky clip is on).</summary>
    public Vector3 Ambient { get; init; }

    /// <summary>The one directional light of the sky (sun by day, moon by night), world space, or null when the sky does not light the scene / is too dark to.</summary>
    public SceneLight? Light { get; init; }

    // The picture's rays, world space: the ray of the pixel at (nx, ny) in -1..1 is normalize(nx * RayX + ny * RayY + RayZ). Unused by the scene viewer (the renderer unprojects there).
    public Vector3 RayX { get; init; }
    public Vector3 RayY { get; init; }
    public Vector3 RayZ { get; init; }

    /// <summary>Where the camera is in the world (the weather's flakes are placed in the world, so the pass needs the eye). Set by <see cref="WithView"/>.</summary>
    public Vector3 EyeWorld { get; init; }

    /// <summary>The camera distance in world units (0 = orthographic): the weather pass turns depth into a distance with it.</summary>
    public float CameraDistance { get; init; }

    /// <summary>True when something besides the sky itself is drawn over the 3D scene (fog, rain, snow).</summary>
    public bool HasWeather => Settings.FogDensity > 0.5 || Settings.Rain > 0.5 || Settings.Snow > 0.5;

    // ------------------------------------------------------------------------------------------------ astronomy

    private static double Rad(double d) => d * Math.PI / 180.0;

    /// <summary>
    /// Direction toward a body at hour angle <paramref name="hourAngleDeg"/> (0 = due south at its highest, -90 = rising in the east) with declination <paramref name="declDeg"/>, seen from
    /// <paramref name="latDeg"/>. World: east = +X, north = -Z (into the screen), up = +Y. Plain spherical astronomy, no singularity at the poles.
    /// </summary>
    public static Vector3 BodyDirection(double hourAngleDeg, double declDeg, double latDeg)
    {
        double h = Rad(hourAngleDeg), d = Rad(declDeg), l = Rad(latDeg);
        double east = -Math.Cos(d) * Math.Sin(h);
        double north = (Math.Sin(d) * Math.Cos(l)) - (Math.Cos(d) * Math.Cos(h) * Math.Sin(l));
        double up = (Math.Sin(d) * Math.Sin(l)) + (Math.Cos(d) * Math.Cos(h) * Math.Cos(l));
        var v = new Vector3((float)east, (float)up, (float)-north);
        return v.LengthSquared() > 1e-12f ? Vector3.Normalize(v) : Vector3.UnitY;
    }

    private static float Smooth(double x, double a, double b)
    {
        double t = Math.Clamp((x - a) / (b - a), 0.0, 1.0);
        return (float)(t * t * (3.0 - (2.0 * t)));
    }

    private static Vector3 Mix(Vector3 a, Vector3 b, double t) => Vector3.Lerp(a, b, (float)Math.Clamp(t, 0.0, 1.0));

    private static float Luma(Vector3 c) => Vector3.Dot(c, new Vector3(0.30f, 0.59f, 0.11f));

    /// <summary>Hash of a whole number to 0..1 (lightning must be the same every time a frame is drawn).</summary>
    private static double Hash(long n)
    {
        unchecked
        {
            ulong x = (ulong)n * 0x9E3779B97F4A7C15UL;
            x ^= x >> 29;
            x *= 0xBF58476D1CE4E5B9UL;
            x ^= x >> 32;
            return (x & 0xFFFFFF) / (double)0x1000000;
        }
    }

    /// <summary>
    /// Lightning: time is cut into slots; each slot may hold one strike (more often the higher <paramref name="amount"/> is), a strike is a quick double flash that fades in about 0.35 s.
    /// Returns 0..1. Pure function of the time.
    /// </summary>
    public static float LightningAt(double seconds, double amount)
    {
        if (amount < 0.5 || seconds < 0.0)
            return 0f;
        const double slot = 1.7;
        double best = 0.0;
        long s0 = (long)Math.Floor(seconds / slot);
        for (long s = s0 - 1; s <= s0; s++)
        {
            if (Hash((s * 7) + 3) > (amount / 100.0 * 0.85))
                continue;
            double t = seconds - ((s + Hash(s * 13 + 1) * 0.7) * slot);
            if (t < 0.0 || t > 0.45)
                continue;
            double flash = Math.Exp(-t * 9.0) * (0.55 + (0.45 * Math.Abs(Math.Sin(t * 38.0))));
            best = Math.Max(best, flash * (0.7 + (0.3 * Hash(s * 31 + 5))));
        }
        return (float)Math.Clamp(best, 0.0, 1.0);
    }

    // ------------------------------------------------------------------------------------------------ baking

    /// <summary>The sky of <paramref name="s"/> at <paramref name="timeSeconds"/> since the clip began. Colours are in display space (what is seen on screen), like the Light clips'.</summary>
    public static SceneSky Bake(in SkySettings s, double timeSeconds)
    {
        double hour = ((s.TimeOfDay % 24.0) + 24.0) % 24.0;
        double hourAngle = (hour - 12.0) * 15.0;
        Vector3 sun = BodyDirection(hourAngle, s.SunTilt, s.Latitude);

        // The moon: its hour angle runs ahead of the sun's by the phase, so a new moon stands next to the sun and a full moon opposite it. A slight tilt keeps it off the sun's path.
        double phase = Math.Clamp(s.MoonPhase, 0.0, 100.0) / 100.0;
        double phaseAngle = phase * 360.0;                  // 0 = new, 180 = full
        Vector3 moon = BodyDirection(hourAngle + phaseAngle, 5.0 + (s.SunTilt * 0.3), s.Latitude);
        float moonIllum = (float)((1.0 - Math.Cos(Rad(phaseAngle))) * 0.5);

        double alt = Math.Asin(Math.Clamp(sun.Y, -1f, 1f)) * 180.0 / Math.PI;
        double moonAlt = Math.Asin(Math.Clamp(moon.Y, -1f, 1f)) * 180.0 / Math.PI;

        double cover = Math.Clamp(s.CloudCoverage / 100.0, 0.0, 1.0);
        double density = Math.Clamp(s.CloudDensity / 100.0, 0.0, 1.0);
        double rain = Math.Clamp(s.Rain / 100.0, 0.0, 1.0);
        double snow = Math.Clamp(s.Snow / 100.0, 0.0, 1.0);
        double haze = Math.Clamp(s.Haze / 100.0, 0.0, 1.0);
        double fog = Math.Clamp(s.FogDensity / 100.0, 0.0, 1.0);

        // How grey and heavy the sky is: cloud cover (thick clouds count more), and precipitation implies cloud
        double overcast = Math.Clamp((Math.Pow(cover, 1.2) * (0.35 + (0.65 * density))) + (0.6 * Math.Max(rain, snow)), 0.0, 1.0);

        // ---- palette by sun elevation
        float day = Smooth(alt, -3.0, 15.0);       // 0 = night / twilight, 1 = full day
        float twi = Smooth(alt, -14.0, -2.0);      // 0 = deep night, 1 = at least civil twilight
        float gold = (float)Math.Max(0.0, 1.0 - (Math.Abs(alt - 2.0) / 11.0));

        Vector3 zenithDay = new(0.14f, 0.36f, 0.80f), zenithDusk = new(0.10f, 0.13f, 0.34f), zenithNight = new(0.008f, 0.012f, 0.035f);
        Vector3 horizonDay = new(0.60f, 0.75f, 0.92f), horizonDusk = new(0.50f, 0.30f, 0.34f), horizonNight = new(0.03f, 0.04f, 0.08f);
        Vector3 goldColor = new(1.00f, 0.52f, 0.24f);

        Vector3 zenith = Mix(zenithNight, Mix(zenithDusk, zenithDay, day), twi);
        Vector3 horizon = Mix(horizonNight, Mix(horizonDusk, horizonDay, day), twi);
        horizon = Mix(horizon, goldColor, gold * 0.75 * (1.0 - (overcast * 0.7)));
        zenith = Mix(zenith, new Vector3(0.45f, 0.20f, 0.30f), gold * 0.18 * (1.0 - overcast));

        // Haze lifts and whitens the horizon band and washes out the blue overhead a little
        Vector3 hazeColor = Mix(new Vector3(0.78f, 0.80f, 0.84f), new Vector3(0.10f, 0.11f, 0.14f), 1.0 - day) * (0.35f + (0.65f * day));
        horizon = Mix(horizon, hazeColor, haze * 0.55);
        zenith = Mix(zenith, hazeColor, haze * 0.20);

        // Overcast: both go grey and dark, the horizon stays a bit lighter than the zenith
        float storm = (float)Math.Clamp((rain * 0.7) + (density * cover * 0.4), 0.0, 1.0);
        Vector3 zenithGrey = new Vector3(Luma(zenith)) * (float)(1.0 - (0.35 * storm));
        Vector3 horizonGrey = new Vector3(Luma(horizon)) * (float)(1.0 - (0.20 * storm));
        zenith = Mix(zenith, zenithGrey, overcast * 0.88);
        horizon = Mix(horizon, horizonGrey, overcast * 0.80);

        // ---- the sun's light, and the sky's other colours
        float lowSun = (float)Math.Clamp(1.0 - (Math.Max(alt, 0.0) / 28.0), 0.0, 1.0);
        Vector3 sunColor = Mix(new Vector3(1.00f, 0.96f, 0.88f), new Vector3(1.00f, 0.50f, 0.20f), Math.Pow(lowSun, 1.6));
        Vector3 moonLight = new(0.55f, 0.66f, 1.00f);

        Vector3 cloudLit = Mix(new Vector3(0.14f, 0.16f, 0.22f) * (0.4f + (0.6f * (float)moonIllum)), sunColor * 1.08f, day);
        cloudLit = Mix(cloudLit, new Vector3(1.0f, 0.62f, 0.45f), gold * 0.55 * (1.0 - overcast));
        Vector3 cloudShade = Mix(cloudLit * 0.42f + (zenith * 0.35f), new Vector3(0.30f, 0.32f, 0.36f) * (0.2f + (0.8f * day)) * (float)(1.0 - (0.45 * storm)), overcast);

        // ---- fog: its own colour, or the horizon's (brightened a touch, fog scatters light)
        Vector3 fogColor = s.FogAuto ? Mix(horizon, new Vector3(Luma(horizon)), 0.35) * 1.05f : s.FogColor;

        float flash = LightningAt(timeSeconds, s.Lightning * (rain > 0.05 || cover > 0.5 ? 1.0 : 0.0));

        // ---- stars / moon visibility
        float stars = (float)((1.0 - Smooth(alt, -12.0, -1.0)) * (1.0 - (0.92 * overcast)) * (1.0 - (0.6 * haze)) * (1.0 - (0.9 * fog)) * (s.Stars / 100.0));
        float moonLevel = s.Moon ? Smooth(moonAlt, -3.0, 3.0) : 0f;

        // ---- light on the scene
        float k = (float)Math.Max(0.0, s.LightIntensity / 100.0);
        float sunUp = Smooth(sun.Y, -0.02, 0.22);
        float sunStrength = sunUp * (float)(1.0 - (0.82 * overcast)) * k;
        float moonStrength = moonLevel * (0.05f + (0.22f * moonIllum)) * (float)(1.0 - (0.7 * overcast)) * k * (1f - sunUp);
        SceneLight? light = null;
        if (s.LightScene)
        {
            if (sunStrength >= moonStrength && sunStrength > 0.01f)
                light = new SceneLight(SceneLightType.Directional, sun, sunColor, sunStrength * (float)ScenePolicy.SunIntensity, 0f, true);
            else if (moonStrength > 0.01f)
                light = new SceneLight(SceneLightType.Directional, moon, moonLight, moonStrength * (float)ScenePolicy.SunIntensity, 0f, true);
        }

        Vector3 ambDay = new Vector3(0.27f, 0.30f, 0.36f) * (float)(1.0 + (0.45 * overcast));
        Vector3 ambDusk = new(0.17f, 0.15f, 0.20f);
        Vector3 ambNight = new Vector3(0.045f, 0.060f, 0.115f) * (0.6f + (0.8f * moonIllum * moonLevel));
        Vector3 ambient = Mix(ambNight, Mix(ambDusk, ambDay, day), twi) * k;
        ambient = Vector3.Clamp(ambient + new Vector3(flash * 0.22f), Vector3.Zero, Vector3.One);

        float exposure = (float)Math.Max(0.0, s.Exposure / 100.0);

        return new SceneSky
        {
            Settings = s,
            TimeSeconds = timeSeconds,
            SunDirection = sun,
            MoonDirection = moon,
            SunElevation = alt,
            SunColor = sunColor,
            Zenith = zenith * exposure,
            Horizon = horizon * exposure,
            CloudLit = cloudLit * exposure,
            CloudShade = cloudShade * exposure,
            FogColor = Vector3.Clamp(fogColor, Vector3.Zero, new Vector3(4f)) * exposure,
            StarLevel = stars,
            MoonLevel = moonLevel,
            Overcast = (float)overcast,
            LightningFlash = flash,
            Ambient = ambient,
            Light = light,
        };
    }

    /// <summary>This sky with the compass turned by <paramref name="yawDegrees"/> about the vertical (the sun, the moon and the light they throw turn with it).</summary>
    public SceneSky Turned(float yawDegrees)
    {
        if (Math.Abs(yawDegrees) < 1e-4f)
            return this;
        Matrix4x4 turn = Matrix4x4.CreateRotationY((float)Rad(-yawDegrees));
        Vector3 Rot(Vector3 v) => Vector3.Normalize(Vector3.TransformNormal(v, turn));
        return this with { SunDirection = Rot(SunDirection), MoonDirection = Rot(MoonDirection), Light = Light is { } l ? l with { Vector = Rot(l.Vector) } : null };
    }

    /// <summary>This sky seen through a camera: the world rays of the picture. <paramref name="viewToWorld"/> is the inverse of the camera's View (null = the identity: the default camera).</summary>
    public SceneSky WithView(Matrix4x4? viewToWorld, double halfW, double halfH, double distance, double cameraDistance)
    {
        Matrix4x4 m = viewToWorld ?? Matrix4x4.Identity;
        return this with
        {
            RayX = Vector3.TransformNormal(new Vector3((float)halfW, 0f, 0f), m),
            RayY = Vector3.TransformNormal(new Vector3(0f, (float)halfH, 0f), m),
            RayZ = Vector3.TransformNormal(new Vector3(0f, 0f, (float)-distance), m),
            EyeWorld = Vector3.Transform(new Vector3(0f, 0f, (float)distance), m),   // the camera sits `distance` in front of the canvas (z = 0) in its own space
            CameraDistance = (float)cameraDistance,
        };
    }

    // ------------------------------------------------------------------------------------------------ native

    private static void Put(Span<float> d, int slot, Vector3 v, float w)
    {
        d[slot * 4] = v.X; d[(slot * 4) + 1] = v.Y; d[(slot * 4) + 2] = v.Z; d[(slot * 4) + 3] = w;
    }

    /// <summary>
    /// The 14 float4 the native sky and weather passes read (SR_SetSky). Keep in step with Native/SceneRenderer/Shaders/SkyShaders.h:
    ///  0 sun dir, haze   1 moon dir, moon level   2 sun colour, overcast   3 zenith, stars   4 horizon, cloud coverage   5 cloud lit, cloud density   6 cloud shade, time
    ///  7 ray X, cloud drift speed   8 ray Y, lightning flash   9 ray Z, camera distance   10 fog colour, fog density (per world unit)   11 rain, snow, wind, world units per metre   12 moon illum, exposure, unused, unused
    ///  13 eye (camera clip), w unused
    /// </summary>
    public void Pack(Span<float> d)
    {
        if (d.Length < PackedFloats)
            throw new ArgumentException("buffer too small", nameof(d));
        d.Slice(0, PackedFloats).Clear();
        SkySettings s = Settings;

        double phaseAngle = Math.Clamp(s.MoonPhase, 0.0, 100.0) / 100.0 * 360.0;
        float illum = (float)((1.0 - Math.Cos(Rad(phaseAngle))) * 0.5);

        Put(d, 0, SunDirection, (float)(s.Haze / 100.0));
        Put(d, 1, MoonDirection, MoonLevel);
        Put(d, 2, SunColor, Overcast);
        Put(d, 3, Zenith, StarLevel);
        Put(d, 4, Horizon, (float)(s.CloudCoverage / 100.0));
        Put(d, 5, CloudLit, (float)(s.CloudDensity / 100.0));
        Put(d, 6, CloudShade, (float)TimeSeconds);
        Put(d, 7, RayX, (float)((s.CloudSpeed / 100.0) + (s.Wind / 100.0 * 0.6)));
        Put(d, 8, RayY, LightningFlash);
        Put(d, 9, RayZ, CameraDistance);

        // Fog: density per WORLD unit (quadratic in the slider): 100 % = visibility of a few metres, 10 % = a light mist that thins what is 100 m away.
        double perMetre = Math.Pow(s.FogDensity / 100.0, 2.0) * 0.45 + (s.FogDensity / 100.0 * 0.01);
        Put(d, 10, FogColor, (float)(perMetre / ScenePolicy.ModelUnitWorld));
        Put(d, 11, new Vector3((float)(s.Rain / 100.0), (float)(s.Snow / 100.0), (float)(s.Wind / 100.0)), (float)ScenePolicy.ModelUnitWorld);   // w: world units per metre (flake sizes)
        Put(d, 12, new Vector3(illum, 1f, 0f), 0f);
        Put(d, 13, EyeWorld, 0f);   // the scene view overwrites the xyz with its own eye (SRRenderer::UploadSky); w is the canvas aspect, set there too
    }
}
