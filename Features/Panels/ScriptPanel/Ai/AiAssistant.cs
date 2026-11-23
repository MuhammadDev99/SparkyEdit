namespace SparkyEdit.ScriptPanel;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The "describe an edit, get a script" loop. The system prompt is the AI guide; every request carries a fresh snapshot of the project
/// (Describe) and the catalog of effects, so the AI works from what exists now. Call from the UI thread.
/// </summary>
public sealed class AiAssistant
{
    private readonly AiSettings _settings;
    private readonly ScriptHost _host;
    private readonly List<AiMessage> _history = [];

    public AiAssistant(AiSettings settings, ScriptHost host)
    {
        _settings = settings;
        _host = host;
    }

    /// <summary>Forgets the conversation (a new request then starts fresh).</summary>
    public void Reset() => _history.Clear();

    /// <summary>The full text to paste into any chat AI by hand: guide, project, catalog and the request.</summary>
    public string BuildManualPrompt(string request) => ScriptGuide.Text + "\n\n" + BuildUserMessage(request);

    private string BuildUserMessage(string request) =>
        "## Current project\n```\n" + _host.DescribeProject() + "\n```\n\n## Catalog\n```\n" + _host.DescribeCatalog() + "\n```\n\n## Request\n" + request;

    /// <summary>Asks the AI for a script for <paramref name="request"/>. Returns the script text.</summary>
    public async Task<string> WriteAsync(string request, CancellationToken ct)
    {
        _history.Clear();
        _history.Add(new AiMessage("user", BuildUserMessage(request)));
        return await AskAsync(ct);
    }

    /// <summary>Sends the error of a failed run back and returns the corrected script.</summary>
    public async Task<string> FixAsync(string error, CancellationToken ct)
    {
        _history.Add(new AiMessage("user", "The script failed and everything it did was rolled back.\n" + error + "\nSend the complete corrected script."));
        return await AskAsync(ct);
    }

    private async Task<string> AskAsync(CancellationToken ct)
    {
        var client = new AiClient(_settings);
        string answer = await client.CompleteAsync(ScriptGuide.Text, _history, ct);
        _history.Add(new AiMessage("assistant", answer));
        string script = AiClient.ExtractScript(answer);
        if (script.Length == 0)
            throw new InvalidOperationException("The AI sent no script.");
        return script;
    }

    /// <summary>
    /// Write, run and (up to <see cref="AiSettings.MaxRetries"/> times) repair. <paramref name="onScript"/> receives each script before it runs,
    /// <paramref name="onStatus"/> short progress lines. Returns the last run result.
    /// </summary>
    public async Task<ScriptRunResult> WriteAndRunAsync(string request, Action<string> onScript, Action<string> onStatus, CancellationToken ct)
    {
        onStatus("Asking the AI...");
        string script = await WriteAsync(request, ct);
        onScript(script);

        ScriptRunResult result = await _host.RunAsync(script);
        for (int attempt = 1; !result.Success && !result.Cancelled && attempt <= _settings.MaxRetries; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            onStatus($"Run failed, asking the AI to fix it ({attempt}/{_settings.MaxRetries})...");
            script = await FixAsync(result.Error ?? "Unknown error.", ct);
            onScript(script);
            result = await _host.RunAsync(script);
        }
        return result;
    }
}
