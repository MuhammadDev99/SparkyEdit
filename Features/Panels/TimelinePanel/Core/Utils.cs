using System;
using System.Text.Json;

namespace SparkyEdit.TimelinePanel.Core;

public static class Utils
{
    public static void PrintJson(object Object)
    {
        JsonSerializerOptions options = new()
        {
            WriteIndented = true, // Pretty-prints with indentation
        };

        string json = JsonSerializer.Serialize(Object, options);
        SparkyLogger.Log(json, "Json", "Debug");
    }
}
