namespace SparkyEdit.Mcp;

using System.Collections.Concurrent;

/// <summary>
/// Where the renderer leaves the reason a shader did not compile, so the MCP tools can hand it to the AI (the renderer otherwise only writes it to the log window).
/// Keyed by kind ("effect" / "transition") and the library id. Written from the render thread, read from the UI thread.
/// </summary>
internal static class ShaderDiagnostics
{
    private static readonly ConcurrentDictionary<string, string> Errors = new();

    public static void Record(string kind, string id, string message) => Errors[kind + ":" + id] = message;

    /// <summary>The compile error recorded for this shader since the last call (null when there is none). Reading it clears it.</summary>
    public static string? Take(string kind, string id) => Errors.TryRemove(kind + ":" + id, out string? message) ? message : null;

    public static void Forget(string kind, string id) => Errors.TryRemove(kind + ":" + id, out _);
}
