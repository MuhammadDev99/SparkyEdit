namespace SparkyEdit.ScriptPanel;

using System;
using System.IO;
using System.Text.Json;

public enum AiProvider
{
    Anthropic,

    /// <summary>Anything that speaks the OpenAI chat-completions format (OpenAI, OpenRouter, LM Studio, Ollama ...).</summary>
    OpenAiCompatible,
}

/// <summary>
/// Settings of the Script panel's AI. Saved to %APPDATA%\SparkyEdit\script-ai.json.
/// NOTE: the API key is stored as plain text in that file (like most desktop tools do); it never goes into the project file.
/// </summary>
public sealed class AiSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SparkyEdit", "script-ai.json");

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public AiProvider Provider { get; set; } = AiProvider.Anthropic;
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "claude-sonnet-5-5";

    /// <summary>Only for <see cref="AiProvider.OpenAiCompatible"/>, e.g. https://api.openai.com/v1 or http://localhost:1234/v1.</summary>
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    /// <summary>How many times a failed script is sent back to the AI for a fix (0 = never).</summary>
    public int MaxRetries { get; set; } = 3;

    /// <summary>Run the script as soon as the AI has written it.</summary>
    public bool AutoRun { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(Model) && (Provider == AiProvider.OpenAiCompatible && IsLocalUrl(BaseUrl) || !string.IsNullOrWhiteSpace(ApiKey));

    private static bool IsLocalUrl(string url) => url.Contains("localhost", StringComparison.OrdinalIgnoreCase) || url.Contains("127.0.0.1", StringComparison.Ordinal);

    public static AiSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<AiSettings>(File.ReadAllText(FilePath)) ?? new AiSettings();
        }
        catch
        {
            // damaged file: start from the defaults
        }
        return new AiSettings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, Json));
        }
        catch
        {
            // not being able to save the AI settings must never break the editor
        }
    }
}
