namespace SparkyEdit.Mcp;

using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// OPTIONAL mouse and keyboard tools (only registered with --mcp-input): for things the scripting API cannot do, such as using a panel the way a person would.
/// Every action first raises one of the editor's own windows and checks that the editor really has the focus; coordinates are pixels inside that window
/// (the top left corner is 0, 0), so a click can never land on another program. Alt+F4 is refused.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class McpInput
{
    // ---------------------------------------------------------------- Win32

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public IntPtr dwExtraInfo; }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT { public uint type; public InputUnion u; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, INPUT[] inputs, int size);
    [DllImport("user32.dll")] private static extern bool SetCursorPos(int x, int y);

    private const uint INPUT_MOUSE = 0, INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002, MOUSEEVENTF_LEFTUP = 0x0004, MOUSEEVENTF_RIGHTDOWN = 0x0008, MOUSEEVENTF_RIGHTUP = 0x0010,
                       MOUSEEVENTF_MIDDLEDOWN = 0x0020, MOUSEEVENTF_MIDDLEUP = 0x0040, MOUSEEVENTF_WHEEL = 0x0800;
    private const uint KEYEVENTF_KEYUP = 0x0002, KEYEVENTF_UNICODE = 0x0004;

    private const string WindowProp = "\"window\": { \"type\": \"string\", \"description\": \"Part of a window title (list_windows). Default: the main editor window.\" }";

    public static void Register(McpTools tools)
    {
        tools.AddExternal("mouse_click",
            "Clicks inside an editor window. x, y are pixels from the window's top left corner (the real window size is printed by screenshot_window). Use only when the script API cannot do the job.",
            $$"""
            {
              "type": "object",
              "properties": {
                {{WindowProp}},
                "x": { "type": "number" }, "y": { "type": "number" },
                "button": { "type": "string", "enum": ["left", "right", "middle"] },
                "double": { "type": "boolean" },
                "modifiers": { "type": "string", "description": "e.g. \"ctrl\", \"shift\", \"ctrl+shift\" held during the click." },
                "screenshot_after": { "type": "boolean", "description": "Also return a screenshot of the window afterwards." }
              },
              "required": ["x", "y"]
            }
            """,
            (a, ct) => RunAsync(a, async (left, top, args) =>
            {
                double x = Args.Num(args, "x")!.Value, y = Args.Num(args, "y")!.Value;
                string button = (Args.Str(args, "button") ?? "left").ToLowerInvariant();
                bool dbl = Args.Bool(args, "double") ?? false;
                using IDisposable mods = HoldModifiers(Args.Str(args, "modifiers"));
                Move(left, top, x, y);
                await Task.Delay(30);
                Click(button);
                if (dbl)
                {
                    await Task.Delay(60);
                    Click(button);
                }
                return $"{(dbl ? "Double-clicked" : "Clicked")} {button} at ({x:0}, {y:0}).";
            }, needs: ["x", "y"]));

        tools.AddExternal("mouse_drag",
            "Presses the mouse at (x1, y1), moves to (x2, y2) in steps and releases. For dragging clips on the timeline, sliders, trim handles. Pixels from the window's top left corner.",
            $$"""
            {
              "type": "object",
              "properties": {
                {{WindowProp}},
                "x1": { "type": "number" }, "y1": { "type": "number" }, "x2": { "type": "number" }, "y2": { "type": "number" },
                "button": { "type": "string", "enum": ["left", "right", "middle"] },
                "steps": { "type": "integer", "description": "Intermediate moves (default 20)." },
                "modifiers": { "type": "string" },
                "screenshot_after": { "type": "boolean" }
              },
              "required": ["x1", "y1", "x2", "y2"]
            }
            """,
            (a, ct) => RunAsync(a, async (left, top, args) =>
            {
                double x1 = Args.Num(args, "x1")!.Value, y1 = Args.Num(args, "y1")!.Value, x2 = Args.Num(args, "x2")!.Value, y2 = Args.Num(args, "y2")!.Value;
                string button = (Args.Str(args, "button") ?? "left").ToLowerInvariant();
                int steps = Math.Clamp(Args.Int(args, "steps") ?? 20, 1, 200);
                using IDisposable mods = HoldModifiers(Args.Str(args, "modifiers"));
                Move(left, top, x1, y1);
                await Task.Delay(40);
                Button(button, down: true);
                try
                {
                    for (int i = 1; i <= steps; i++)
                    {
                        Move(left, top, x1 + (x2 - x1) * i / steps, y1 + (y2 - y1) * i / steps);
                        await Task.Delay(10);
                    }
                    await Task.Delay(40);
                }
                finally
                {
                    Button(button, down: false);
                }
                return $"Dragged {button} from ({x1:0}, {y1:0}) to ({x2:0}, {y2:0}).";
            }, needs: ["x1", "y1", "x2", "y2"]));

        tools.AddExternal("mouse_scroll",
            "Scrolls the mouse wheel at a point inside an editor window (positive clicks = up / zoom in on most panels).",
            $$"""
            {
              "type": "object",
              "properties": {
                {{WindowProp}},
                "x": { "type": "number" }, "y": { "type": "number" },
                "clicks": { "type": "integer", "description": "Wheel notches, -50..50." },
                "modifiers": { "type": "string" },
                "screenshot_after": { "type": "boolean" }
              },
              "required": ["x", "y", "clicks"]
            }
            """,
            (a, ct) => RunAsync(a, async (left, top, args) =>
            {
                double x = Args.Num(args, "x")!.Value, y = Args.Num(args, "y")!.Value;
                int clicks = Math.Clamp(Args.Int(args, "clicks") ?? 0, -50, 50);
                using IDisposable mods = HoldModifiers(Args.Str(args, "modifiers"));
                Move(left, top, x, y);
                await Task.Delay(30);
                for (int i = 0; i < Math.Abs(clicks); i++)
                {
                    Send([Mouse(MOUSEEVENTF_WHEEL, (uint)(clicks > 0 ? 120 : -120))]);
                    await Task.Delay(20);
                }
                return $"Scrolled {clicks} at ({x:0}, {y:0}).";
            }, needs: ["x", "y", "clicks"]));

        tools.AddExternal("key_press",
            "Presses a key or a combination in an editor window, e.g. \"space\", \"ctrl+z\", \"ctrl+shift+s\", \"delete\", \"left\", \"f5\", \"enter\". Alt+F4 is refused.",
            $$"""
            {
              "type": "object",
              "properties": {
                {{WindowProp}},
                "keys": { "type": "string", "description": "Modifiers and one key joined by +." },
                "repeat": { "type": "integer", "description": "How many times (default 1, at most 50)." },
                "screenshot_after": { "type": "boolean" }
              },
              "required": ["keys"]
            }
            """,
            (a, ct) => RunAsync(a, async (_, _, args) =>
            {
                string keys = Args.Str(args, "keys") ?? string.Empty;
                int repeat = Math.Clamp(Args.Int(args, "repeat") ?? 1, 1, 50);
                if (!TryParseCombo(keys, out List<ushort> mods, out ushort key, out string? problem))
                    throw new ArgumentException(problem);
                for (int r = 0; r < repeat; r++)
                {
                    var down = new List<INPUT>();
                    foreach (ushort m in mods)
                        down.Add(Key(m, up: false));
                    down.Add(Key(key, up: false));
                    down.Add(Key(key, up: true));
                    for (int i = mods.Count - 1; i >= 0; i--)
                        down.Add(Key(mods[i], up: true));
                    Send(down.ToArray());
                    await Task.Delay(40);
                }
                return $"Pressed {keys}{(repeat > 1 ? " x" + repeat : string.Empty)}.";
            }, needs: ["keys"], needsPoint: false));

        tools.AddExternal("type_text",
            "Types text into the focused text box of an editor window (click the box first with mouse_click). At most 500 characters.",
            $$"""
            {
              "type": "object",
              "properties": {
                {{WindowProp}},
                "text": { "type": "string" },
                "screenshot_after": { "type": "boolean" }
              },
              "required": ["text"]
            }
            """,
            (a, ct) => RunAsync(a, async (_, _, args) =>
            {
                string text = Args.Str(args, "text") ?? string.Empty;
                if (text.Length > 500)
                    throw new ArgumentException("text is limited to 500 characters.");
                var inputs = new List<INPUT>();
                foreach (char c in text)
                {
                    inputs.Add(Unicode(c, up: false));
                    inputs.Add(Unicode(c, up: true));
                }
                Send(inputs.ToArray());
                await Task.Delay(40);
                return $"Typed {text.Length} character(s).";
            }, needs: ["text"], needsPoint: false));
    }

    // ---------------------------------------------------------------- runner

    private static readonly SemaphoreSlim InputGate = new(1, 1);

    private static async Task<McpResult> RunAsync(JObject args, Func<int, int, JObject, Task<string>> action, string[] needs, bool needsPoint = true)
    {
        foreach (string key in needs)
        {
            if (args[key] == null)
                return McpResult.Error($"{key} is required.");
        }

        await InputGate.WaitAsync();
        try
        {
            if (!WindowCapture.TryFocus(Args.Str(args, "window"), out int left, out int top, out int width, out int height, out string? error))
                return McpResult.Error(error ?? "The window could not be focused.");

            if (needsPoint)
            {
                foreach (string key in needs)
                {
                    if (key is "x" or "x1" or "x2" or "y" or "y1" or "y2" && Args.Num(args, key) is double v)
                    {
                        double limit = key.StartsWith("x", StringComparison.Ordinal) ? width : height;
                        if (v < 0 || v >= limit)
                            return McpResult.Error($"{key} = {v:0} is outside the window ({width}x{height} pixels).");
                    }
                }
            }

            string message;
            try
            {
                message = await action(left, top, args);
            }
            catch (ArgumentException ex)
            {
                return McpResult.Error(ex.Message);
            }

            await Task.Delay(250); // let the editor react before anybody looks
            McpResult result = McpResult.Text(message);
            if (Args.Bool(args, "screenshot_after") ?? false)
            {
                ShotResult shot = await WindowCapture.CaptureAsync(Args.Str(args, "window"), 1600, "auto", bringToFront: false);
                if (shot.Png != null)
                    result.AddText(shot.Description).AddImage(shot.Png);
            }
            return result;
        }
        finally
        {
            InputGate.Release();
        }
    }

    // ---------------------------------------------------------------- low level

    private static void Send(INPUT[] inputs)
    {
        if (!WindowCapture.ForegroundIsOurs())
            throw new InvalidOperationException("The editor lost the focus; no input was sent.");
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private static INPUT Mouse(uint flags, uint data = 0) => new() { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flags, mouseData = data } } };

    private static INPUT Key(ushort vk, bool up) => new() { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vk, dwFlags = up ? KEYEVENTF_KEYUP : 0 } } };

    private static INPUT Unicode(char c, bool up) => new() { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = c, dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0) } } };

    private static void Move(int left, int top, double x, double y)
    {
        if (!WindowCapture.ForegroundIsOurs())
            throw new InvalidOperationException("The editor lost the focus; no input was sent.");
        SetCursorPos(left + (int)Math.Round(x), top + (int)Math.Round(y));
    }

    private static void Button(string button, bool down)
    {
        (uint downFlag, uint upFlag) = button switch
        {
            "right" => (MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP),
            "middle" => (MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP),
            _ => (MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP),
        };
        // the release is always sent, even if the focus moved: a button must never stay held
        if (down)
            Send([Mouse(downFlag)]);
        else
            SendInput(1, [Mouse(upFlag)], Marshal.SizeOf<INPUT>());
    }

    private static void Click(string button)
    {
        Button(button, down: true);
        Button(button, down: false);
    }

    private sealed class ModifierScope(List<ushort> keys) : IDisposable
    {
        public void Dispose()
        {
            for (int i = keys.Count - 1; i >= 0; i--)
                SendInput(1, [Key(keys[i], up: true)], Marshal.SizeOf<INPUT>());
        }
    }

    private static IDisposable HoldModifiers(string? modifiers)
    {
        var held = new List<ushort>();
        if (!string.IsNullOrWhiteSpace(modifiers))
        {
            foreach (string part in modifiers.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int vk = part.ToLowerInvariant() switch
                {
                    "ctrl" or "control" => 0x11,
                    "shift" => 0x10,
                    "alt" => 0x12,
                    _ => throw new ArgumentException($"Unknown modifier '{part}'. Use ctrl, shift or alt."),
                };
                held.Add((ushort)vk);
            }
        }
        foreach (ushort vk in held)
            Send([Key(vk, up: false)]);
        return new ModifierScope(held);
    }

    private static bool TryParseCombo(string combo, out List<ushort> modifiers, out ushort key, out string? problem)
    {
        modifiers = [];
        key = 0;
        problem = null;
        string[] parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            problem = "keys is empty.";
            return false;
        }

        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i].ToLowerInvariant();
            bool last = i == parts.Length - 1;
            int? vk = p switch
            {
                "ctrl" or "control" => 0x11,
                "shift" => 0x10,
                "alt" => 0x12,
                "win" or "windows" or "meta" or "cmd" => null,
                "enter" or "return" => 0x0D,
                "esc" or "escape" => 0x1B,
                "tab" => 0x09,
                "space" => 0x20,
                "backspace" => 0x08,
                "delete" or "del" => 0x2E,
                "insert" => 0x2D,
                "home" => 0x24,
                "end" => 0x23,
                "pageup" => 0x21,
                "pagedown" => 0x22,
                "left" => 0x25,
                "up" => 0x26,
                "right" => 0x27,
                "down" => 0x28,
                "plus" => 0xBB,
                "minus" => 0xBD,
                "comma" => 0xBC,
                "period" => 0xBE,
                _ when p.Length == 1 && p[0] >= 'a' && p[0] <= 'z' => p[0] - 'a' + 0x41,
                _ when p.Length == 1 && p[0] >= '0' && p[0] <= '9' => p[0] - '0' + 0x30,
                _ when p.Length is 2 or 3 && p[0] == 'f' && int.TryParse(p.AsSpan(1), out int n) && n is >= 1 and <= 12 => 0x6F + n,
                _ => null,
            };
            if (vk == null)
            {
                problem = $"Unknown key '{parts[i]}'.";
                return false;
            }

            bool isModifier = vk is 0x11 or 0x10 or 0x12;
            if (last)
            {
                key = (ushort)vk.Value; // a lone modifier is allowed ("shift")
            }
            else if (isModifier)
            {
                modifiers.Add((ushort)vk.Value);
            }
            else
            {
                problem = $"'{parts[i]}' must be the last part of the combination.";
                return false;
            }
        }

        if (modifiers.Contains(0x12) && key == 0x73) // Alt+F4
        {
            problem = "Alt+F4 is refused (it would close the editor).";
            return false;
        }
        return true;
    }
}
