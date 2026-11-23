namespace SparkyEdit.Dev.SelfTests;

using SparkyEdit.PlaybackPipeline.SceneComposition;
using SparkyEdit.TimelinePanel.Core;
using System;
using System.Linq;
using System.Numerics;

/// <summary>
/// <c>SparkyEdit.exe --sky-test</c> checks the Sky clip's maths without media files or a GPU: where the sun and moon are at every hour, the light and colours the sky bakes,
/// lightning being a pure function of time, the packed layout the native renderer reads, and the Sky effect's definition. Exit code 0 = all passed.
/// </summary>
public static class SkySelfTest
{
    public const string Flag = "--sky-test";

    private static int _failures;

    private static SkySettings Clear(double hour) => new(
        TimeOfDay: hour, Latitude: 40, SunTilt: 0, Haze: 0, CloudCoverage: 0, CloudDensity: 50, CloudSpeed: 100, Stars: 100, Moon: true, MoonPhase: 50,
        FogDensity: 0, FogAuto: true, FogColor: new Vector3(0.5f), Rain: 0, Snow: 0, Wind: 0, Lightning: 0, LightScene: true, LightIntensity: 100, Exposure: 100);

    public static int Run(string[] args)
    {
        _ = args;

        // 1. The sun's path (lat 40, equinox): due south and 50 degrees up at noon, rising east, setting west, below the horizon at midnight
        Vector3 noon = SceneSky.BodyDirection(0, 0, 40);
        Check("noon: the sun is 50 degrees up", Math.Abs(Math.Asin(noon.Y) * 180 / Math.PI - 50.0) < 0.01);
        Check("noon: the sun is in the south (toward the viewer, +Z)", noon.Z > 0.6f && Math.Abs(noon.X) < 1e-4f);
        Vector3 morning = SceneSky.BodyDirection(-90, 0, 40);
        Check("06:00: the sun is on the horizon in the east (+X)", Math.Abs(morning.Y) < 1e-4f && morning.X > 0.99f);
        Vector3 evening = SceneSky.BodyDirection(90, 0, 40);
        Check("18:00: the sun sets in the west (-X)", Math.Abs(evening.Y) < 1e-4f && evening.X < -0.99f);
        Check("midnight: the sun is below the horizon", SceneSky.BodyDirection(180, 0, 40).Y < -0.7f);
        Check("directions are unit length", Math.Abs(SceneSky.BodyDirection(33, 12, -55).Length() - 1f) < 1e-5f);
        Check("the pole has no singularity", float.IsFinite(SceneSky.BodyDirection(45, 10, 90).X));

        // 2. Time of day wraps, and bakes to the matching elevation
        SceneSky a = SceneSky.Bake(Clear(12), 0), b = SceneSky.Bake(Clear(36), 0), c = SceneSky.Bake(Clear(-12), 0);
        Check("time of day wraps every 24 hours (36 = 12)", Vector3.Distance(a.SunDirection, b.SunDirection) < 1e-4f);
        Check("time of day wraps below 0 (-12 = 12)", Vector3.Distance(a.SunDirection, c.SunDirection) < 1e-4f);
        Check("noon elevation is reported in degrees", Math.Abs(a.SunElevation - 50.0) < 0.01);

        // 3. Light: the sun by day, the moon by night, less under cloud, nothing when switched off
        SceneSky day = SceneSky.Bake(Clear(12), 0), night = SceneSky.Bake(Clear(0), 0);
        Check("noon: the sky lights the scene with the sun", day.Light is { Type: SceneLightType.Directional } && day.Light.Value.Intensity > 0.9f);
        Check("midnight: a dim bluish moon light or none, never the sun", night.Light == null || (night.Light.Value.Intensity < 0.45f && night.Light.Value.Color.Z > night.Light.Value.Color.X));
        Check("midnight is darker than noon (ambient)", night.Ambient.Y < day.Ambient.Y * 0.5f);
        SkySettings grey = Clear(12) with { CloudCoverage = 100, CloudDensity = 100 };
        Check("a full overcast cuts the sun's strength", SceneSky.Bake(grey, 0).Light!.Value.Intensity < day.Light!.Value.Intensity * 0.4f);
        Check("Light the Scene off: no light from the sky", SceneSky.Bake(Clear(12) with { LightScene = false }, 0).Light == null);
        Check("Light Intensity scales the light", Math.Abs(SceneSky.Bake(Clear(12) with { LightIntensity = 50 }, 0).Light!.Value.Intensity - (day.Light!.Value.Intensity * 0.5f)) < 1e-4f);

        // 4. Look: stars only at night, golden horizon at sunrise, a full moon opposite the sun
        Check("stars are out at midnight", night.StarLevel > 0.9f);
        Check("no stars at noon", day.StarLevel < 0.01f);
        SceneSky dawn = SceneSky.Bake(Clear(6.2), 0);
        Check("sunrise: the horizon is warmer than the zenith (red over blue)", dawn.Horizon.X > dawn.Horizon.Z && dawn.Zenith.Z > dawn.Zenith.X);
        Check("a full moon stands opposite the sun", Vector3.Dot(day.SunDirection, day.MoonDirection) < -0.95f);
        SceneSky newMoon = SceneSky.Bake(Clear(12) with { MoonPhase = 0 }, 0);
        Check("a new moon stands next to the sun", Vector3.Dot(newMoon.SunDirection, newMoon.MoonDirection) > 0.95f);
        Check("rain greys the sky", SceneSky.Bake(Clear(12) with { Rain = 100 }, 0).Overcast > 0.5f);
        Check("the compass turns the sun but not its height", Math.Abs(day.Turned(90).SunDirection.Y - day.SunDirection.Y) < 1e-4f && Vector3.Distance(day.Turned(90).SunDirection, day.SunDirection) > 0.5f);
        Check("the compass turns the light with the sun", Vector3.Distance(day.Turned(90).Light!.Value.Vector, day.Turned(90).SunDirection) < 1e-4f);

        // 5. Lightning is a pure function of time: the same frame is always the same picture
        Check("lightning: zero when switched off", SceneSky.LightningAt(12.3, 0) == 0f);
        Check("lightning: same time, same flash", SceneSky.LightningAt(7.77, 80) == SceneSky.LightningAt(7.77, 80));
        double peak = Enumerable.Range(0, 2000).Max(i => SceneSky.LightningAt(i * 0.05, 100));
        Check("lightning: a strong storm flashes within 100 s", peak > 0.3);
        Check("lightning stays within 0..1", Enumerable.Range(0, 2000).All(i => SceneSky.LightningAt(i * 0.05, 100) is >= 0f and <= 1f));
        double weak = Enumerable.Range(0, 400).Count(i => SceneSky.LightningAt(i * 0.05, 10) > 0.05);
        double strong = Enumerable.Range(0, 400).Count(i => SceneSky.LightningAt(i * 0.05, 100) > 0.05);
        Check("lightning: more often at a higher setting", strong >= weak);

        // 6. The picture's rays: the centre of the picture looks along the camera's axis
        SceneSky view = day.WithView(null, 1.78, 1.0, 2.14, 2.14);
        Check("default camera: the centre ray is straight into the scene (-Z)", view.RayZ == new Vector3(0, 0, -2.14f));
        Check("default camera: the picture edges are along X and Y", view.RayX.X > 1.7f && view.RayY.Y > 0.99f);
        Check("the camera distance is kept for the weather", view.CameraDistance == 2.14f);

        // 7. What the native renderer reads
        var packed = new float[SceneSky.PackedFloats];
        view.Pack(packed);
        Check("pack: 14 float4", SceneSky.PackedFloats == 56);
        Check("pack: every number is finite", packed.All(float.IsFinite));
        Check("pack: slot 0 is the sun's direction", packed[0] == view.SunDirection.X && packed[1] == view.SunDirection.Y && packed[2] == view.SunDirection.Z);
        Check("pack: slot 9 holds the camera distance", packed[(9 * 4) + 3] == 2.14f);
        Check("pack: no weather, no fog", packed[(10 * 4) + 3] == 0f && packed[11 * 4] == 0f && packed[(11 * 4) + 1] == 0f);
        SceneSky storm = SceneSky.Bake(Clear(12) with { FogDensity = 50, Rain = 70, Snow = 20, Wind = -30 }, 4.0).WithView(null, 1.78, 1.0, 2.14, 2.14);
        storm.Pack(packed);
        Check("pack: fog density is per world unit and positive", packed[(10 * 4) + 3] > 0f);
        Check("pack: rain, snow and wind", Math.Abs(packed[11 * 4] - 0.7f) < 1e-5f && Math.Abs(packed[(11 * 4) + 1] - 0.2f) < 1e-5f && Math.Abs(packed[(11 * 4) + 2] + 0.3f) < 1e-5f);
        Check("pack: the time reaches the shader", Math.Abs(packed[(6 * 4) + 3] - 4.0f) < 1e-5f);
        Check("HasWeather is true with fog, rain or snow, false without", storm.HasWeather && !day.HasWeather);
        Check("pack refuses a buffer that is too small", ThrowsOnShortBuffer(storm));

        // 8. The Sky effect
        EffectDef sky = EffectRegistry.Sky;
        Check("the Sky effect is registered", EffectRegistry.All.Contains(sky) && EffectRegistry.Find("sky") == sky);
        Check("parameter keys are unique", sky.Params.Select(p => p.Key).Distinct().Count() == sky.Params.Count);
        Check("Time of Day defaults to noon", sky.FindParam("timeOfDay")!.Default.X == 12.0);
        Check("every parameter the scene builder reads exists", new[] { "timeOfDay", "latitude", "sunTilt", "haze", "stars", "moon", "moonPhase", "cloudCoverage", "cloudDensity", "cloudSpeed", "fogDensity", "fogAuto", "fogColor", "rain", "snow", "wind", "lightning", "lightScene", "lightIntensity", "exposure" }.All(k => sky.FindParam(k) != null));
        Check("the defaults make a clear day with no weather", sky.FindParam("rain")!.Default.X == 0 && sky.FindParam("snow")!.Default.X == 0 && sky.FindParam("fogDensity")!.Default.X == 0);

        Console.WriteLine(_failures == 0 ? "\nAll sky checks passed." : $"\n{_failures} sky check(s) FAILED.");
        return _failures == 0 ? 0 : 1;
    }

    private static bool ThrowsOnShortBuffer(SceneSky s)
    {
        try
        {
            s.Pack(new float[10]);
            return false;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    private static void Check(string name, bool ok)
    {
        if (!ok)
            _failures++;
        Console.WriteLine($"{(ok ? "ok  " : "FAIL")} {name}");
    }
}
