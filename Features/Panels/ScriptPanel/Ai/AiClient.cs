namespace SparkyEdit.ScriptPanel;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

public sealed record AiMessage(string Role, string Content); // Role: "user" | "assistant"

/// <summary>Minimal chat client for Anthropic and OpenAI-compatible endpoints. No streaming: one request, one answer.</summary>
public sealed class AiClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    private readonly AiSettings _settings;

    public AiClient(AiSettings settings) => _settings = settings;

    public async Task<string> CompleteAsync(string system, IReadOnlyList<AiMessage> messages, CancellationToken ct)
    {
        if (!_settings.IsConfigured)
            throw new InvalidOperationException("The AI is not set up yet. Open the AI settings and enter a model and an API key.");

        return _settings.Provider == AiProvider.Anthropic
            ? await AnthropicAsync(system, messages, ct)
            : await OpenAiAsync(system, messages, ct);
    }

    private async Task<string> AnthropicAsync(string system, IReadOnlyList<AiMessage> messages, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["model"] = _settings.Model,
            ["max_tokens"] = 8000,
            ["system"] = system,
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)new JsonObject { ["role"] = m.Role, ["content"] = m.Content }).ToArray()),
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.anthropic.com/v1/messages")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("x-api-key", _settings.ApiKey);
        request.Headers.Add("anthropic-version", "2023-06-01");

        JsonNode root = await SendAsync(request, ct);
        var text = new StringBuilder();
        if (root["content"] is JsonArray blocks)
        {
            foreach (JsonNode? block in blocks)
            {
                if (block?["type"]?.GetValue<string>() == "text")
                    text.Append(block["text"]?.GetValue<string>());
            }
        }
        return text.ToString();
    }

    private async Task<string> OpenAiAsync(string system, IReadOnlyList<AiMessage> messages, CancellationToken ct)
    {
        var list = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = system } };
        foreach (AiMessage m in messages)
            list.Add(new JsonObject { ["role"] = m.Role, ["content"] = m.Content });

        var body = new JsonObject { ["model"] = _settings.Model, ["messages"] = list };
        string url = _settings.BaseUrl.TrimEnd('/') + "/chat/completions";

        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(_settings.ApiKey))
            request.Headers.Add("Authorization", "Bearer " + _settings.ApiKey);

        JsonNode root = await SendAsync(request, ct);
        return root["choices"]?[0]?["message"]?["content"]?.GetValue<string>() ?? string.Empty;
    }

    private static async Task<JsonNode> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        using HttpResponseMessage response = await Http.SendAsync(request, ct);
        string text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"The AI service answered {(int)response.StatusCode}: {ErrorText(text)}");
        return JsonNode.Parse(text) ?? throw new InvalidOperationException("The AI service sent an empty answer.");
    }

    private static string ErrorText(string body)
    {
        try
        {
            JsonNode? node = JsonNode.Parse(body);
            string? message = node?["error"]?["message"]?.GetValue<string>() ?? node?["error"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(message))
                return message;
        }
        catch
        {
            // not JSON: show it as it is
        }
        return body.Length > 300 ? body[..300] + "..." : body;
    }

    private static readonly Regex Fence = new(@"```(?:csharp|cs|c#)?[ \t]*\r?\n(.*?)```", RegexOptions.Singleline | RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>The script inside the first code fence of an AI answer; the whole answer when it has no fence.</summary>
    public static string ExtractScript(string answer)
    {
        Match m = Fence.Match(answer);
        return (m.Success ? m.Groups[1].Value : answer).Trim();
    }
}
