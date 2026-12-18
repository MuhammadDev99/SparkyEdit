namespace SparkyEdit.CustomElementsPanel;

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Draws the pictures of the cards: starts an element's worker (the same process and wire protocol the editor uses for a custom clip, see docs/ai/subsystems/custom-clip-contract.md),
/// sends it a one line request with the default parameters and reads one frame back. One worker per element, kept alive while the app runs; requests are served one at a time.
/// A worker that dies is restarted by the next request. Workers end by themselves when the app does (their stdin closes).
/// </summary>
internal sealed class CustomElementRunner
{
    internal sealed record Frame(byte[] Bgra, int Width, int Height);

    private static readonly Dictionary<string, CustomElementRunner> s_runners = new(StringComparer.OrdinalIgnoreCase);

    private readonly CustomElementLibrary.Element _element;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private Process? _process;

    private CustomElementRunner(CustomElementLibrary.Element element) => _element = element;

    /// <summary>The runner of an element (one per manifest; UI thread).</summary>
    public static CustomElementRunner For(CustomElementLibrary.Element element)
    {
        if (!s_runners.TryGetValue(element.ManifestPath, out CustomElementRunner? runner))
        {
            runner = new CustomElementRunner(element);
            s_runners[element.ManifestPath] = runner;
        }
        return runner;
    }

    /// <summary>The element at second <paramref name="time"/>, or null when its worker could not make the picture.</summary>
    public async Task<Frame?> RenderAsync(double time, int width, int height)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() => RenderBlocking(time, width, height)).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private Frame? RenderBlocking(double time, int width, int height)
    {
        try
        {
            Process p = EnsureStarted();
            string line = string.Create(CultureInfo.InvariantCulture,
                $"{{\"frame\":{(int)Math.Round(time * _element.Fps)},\"time\":{time:R},\"fps\":{_element.Fps:R},\"width\":{width},\"height\":{height},\"reset\":false,\"params\":{{}}}}\n");
            byte[] bytes = Encoding.UTF8.GetBytes(line);
            Stream input = p.StandardInput.BaseStream;
            input.Write(bytes, 0, bytes.Length);
            input.Flush();

            Stream output = p.StandardOutput.BaseStream;
            byte[] header = ReadExact(output, 16);
            if (header[0] != 'S' || header[1] != 'P' || header[2] != 'C' || header[3] != 'F')
                throw new InvalidDataException("not a frame");
            int w = BitConverter.ToInt32(header, 4), h = BitConverter.ToInt32(header, 8);
            uint flags = BitConverter.ToUInt32(header, 12);
            if ((flags & 2u) != 0)
            {
                ReadExact(output, Math.Clamp(w, 0, 1 << 16)); // the error text: the card just stays empty
                return null;
            }
            if (w < 1 || h < 1 || (long)w * h * 4 > 64L * 1024 * 1024)
                throw new InvalidDataException("bad frame size");
            return new Frame(ReadExact(output, w * h * 4), w, h);
        }
        catch (Exception)
        {
            Stop(); // the next request starts a fresh worker
            return null;
        }
    }

    private Process EnsureStarted()
    {
        if (_process is { HasExited: false } running)
            return running;

        string exe = Path.GetFullPath(Path.Combine(_element.Folder, _element.Command[0]));
        var info = new ProcessStartInfo(exe)
        {
            WorkingDirectory = _element.Folder,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        for (int i = 1; i < _element.Command.Length; i++)
            info.ArgumentList.Add(_element.Command[i]);

        Process p = Process.Start(info) ?? throw new InvalidOperationException("worker did not start");
        p.ErrorDataReceived += (_, _) => { }; // (never let a chatty worker fill its stderr pipe)
        p.BeginErrorReadLine();
        _process = p;
        return p;
    }

    private void Stop()
    {
        try
        {
            _process?.Kill();
        }
        catch (Exception)
        {
            // already gone
        }
        _process = null;
    }

    private static byte[] ReadExact(Stream s, int count)
    {
        byte[] buffer = new byte[count];
        int got = 0;
        while (got < count)
        {
            int n = s.Read(buffer, got, count - got);
            if (n <= 0)
                throw new EndOfStreamException();
            got += n;
        }
        return buffer;
    }
}
