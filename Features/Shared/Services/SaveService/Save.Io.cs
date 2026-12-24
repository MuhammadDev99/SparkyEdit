namespace SparkyEdit.Features;

using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

/// <summary>
/// Reading and writing the file. No UI, no engine: just bytes, JSON and the version chain.
/// Writes are atomic (temp file, then replace), the same idea as <see cref="SettingsStore"/>.
/// </summary>
internal static class SparkyIo
{
    private static readonly JsonSerializer Serializer = JsonSerializer.Create(new JsonSerializerSettings
    {
        Formatting = Formatting.Indented,
        Converters = { new StringEnumConverter() },
        DateTimeZoneHandling = DateTimeZoneHandling.Utc,
        // Always build fresh collections and set them through the (init) setters, never "populate" the `= []` defaults of the DTOs
        ObjectCreationHandling = ObjectCreationHandling.Replace,
    });

    // ---- migrations: one entry per breaking change, oldest first. ----
    private static readonly IReadOnlyList<ISparkyMigration> Migrations = [new MigrateV1ToV2(), new MigrateV2ToV3(), new MigrateV3ToV4(), new MigrateV4ToV5(), new MigrateV5ToV6(), new MigrateV6ToV7(), new MigrateV7ToV8(), new MigrateV8ToV9(), new MigrateV9ToV10(), new MigrateV10ToV11(), new MigrateV11ToV12(), new MigrateV12ToV13(), new MigrateV13ToV14()];

    // =========================================================================
    // WRITE  (background thread)
    // =========================================================================

    /// <summary>
    /// Swaps the finished temp file in. Retried a few times on IOException: a sync client (OneDrive) or an antivirus scan
    /// can hold the target for a moment, and the temp file is complete, so trying again is always safe.
    /// </summary>
    private static void Commit(string temp, string path)
    {
        for (int attempt = 1; ; attempt++)
        {
            try
            {
                if (File.Exists(path))
                    File.Replace(temp, path, path + SparkyFormat.BackupSuffix, ignoreMetadataErrors: true);
                else
                    File.Move(temp, path);
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }

    /// <summary>Serializes to "path.tmp", then replaces <paramref name="path"/> (keeping the previous file as "path.bak").</summary>
    public static void Write(string path, SparkyFile file)
    {
        string temp = path + ".tmp";
        try
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                using var writer = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024, leaveOpen: true);
                using var json = new JsonTextWriter(writer) { Formatting = Formatting.Indented };
                Serializer.Serialize(json, file);
                json.Flush();
                writer.Flush();
                stream.Flush(flushToDisk: true); // the bytes are really on disk before the old file is replaced
            }

            Commit(temp, path);
        }
        catch (UnauthorizedAccessException ex)
        {
            TryDelete(temp);
            throw new SparkyFileException(SparkyFileErrorCode.AccessDenied, $"SparkyEdit is not allowed to write '{path}'.", ex);
        }
        catch (Exception ex) when (ex is IOException or JsonException or NotSupportedException or ArgumentException)
        {
            TryDelete(temp);
            throw new SparkyFileException(SparkyFileErrorCode.WriteFailed, $"Could not write '{path}': {ex.Message}", ex);
        }
    }

    // =========================================================================
    // READ  (background thread)
    // =========================================================================

    /// <summary>
    /// Reads a project: checks the magic and the version, runs the migrations, deserializes.
    /// Throws <see cref="SparkyFileException"/> with a user-facing message for everything that can go wrong.
    /// </summary>
    public static SparkyFile Read(string path)
    {
        if (!File.Exists(path))
            throw new SparkyFileException(SparkyFileErrorCode.NotFound, $"'{path}' does not exist.");

        JObject root;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            using var json = new JsonTextReader(reader) { DateParseHandling = DateParseHandling.None };

            JToken token;
            try
            {
                token = JToken.ReadFrom(json);
            }
            catch (JsonReaderException ex)
            {
                // Not JSON at all (or cut off). A cut-off sparky file still starts with its magic.
                bool looksLikeOurs = LooksLikeSparky(path);
                throw new SparkyFileException(
                    looksLikeOurs ? SparkyFileErrorCode.Corrupt : SparkyFileErrorCode.NotASparkyFile,
                    looksLikeOurs
                        ? "The project file is damaged or incomplete."
                        : "This is not a SparkyEdit project file.",
                    ex
                );
            }

            root = token as JObject
                ?? throw new SparkyFileException(SparkyFileErrorCode.NotASparkyFile, "This is not a SparkyEdit project file.");
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new SparkyFileException(SparkyFileErrorCode.AccessDenied, $"SparkyEdit is not allowed to read '{path}'.", ex);
        }
        catch (IOException ex)
        {
            throw new SparkyFileException(SparkyFileErrorCode.AccessDenied, $"Could not read '{path}': {ex.Message}", ex);
        }

        // The serializer writes "Format" / "FormatVersion" (no naming policy), so look properties up ignoring case.
        JToken? formatToken = root.GetValue("format", StringComparison.OrdinalIgnoreCase);
        if (!string.Equals(formatToken?.Type == JTokenType.String ? (string?)formatToken : null, SparkyFormat.Magic, StringComparison.Ordinal))
            throw new SparkyFileException(SparkyFileErrorCode.NotASparkyFile, "This is not a SparkyEdit project file.");

        JToken? versionToken = root.GetValue("formatVersion", StringComparison.OrdinalIgnoreCase);
        if (versionToken?.Type != JTokenType.Integer)
            throw new SparkyFileException(SparkyFileErrorCode.Corrupt, "The project file has no version number.");

        int version = (int)versionToken!;
        CheckVersion(version);

        Upgrade(root, version);

        try
        {
            return root.ToObject<SparkyFile>(Serializer)
                ?? throw new SparkyFileException(SparkyFileErrorCode.Corrupt, "The project file is empty.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidCastException or FormatException or OverflowException)
        {
            throw new SparkyFileException(SparkyFileErrorCode.Corrupt, $"The project file is damaged: {ex.Message}", ex);
        }
    }

    // =========================================================================
    // PEEK  (background thread)
    // =========================================================================

    /// <summary>
    /// Reads only the header of a project (format, version, writer, time, name) and stops before the assets, so even a huge project costs a
    /// few KB of reading. Same errors and version checks as <see cref="Read"/>. It does NOT prove the rest of the file is sound:
    /// a damaged body is only found by the real open.
    /// </summary>
    public static ProjectPeek PeekHeader(string path)
    {
        if (!File.Exists(path))
            throw new SparkyFileException(SparkyFileErrorCode.NotFound, $"'{path}' does not exist.");

        string? format = null;
        int? version = null;
        string writtenBy = string.Empty;
        string savedAt = string.Empty;
        string name = Path.GetFileNameWithoutExtension(path);

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            using var json = new JsonTextReader(reader) { DateParseHandling = DateParseHandling.None };

            if (!json.Read() || json.TokenType != JsonToken.StartObject)
                throw new SparkyFileException(SparkyFileErrorCode.NotASparkyFile, "This is not a SparkyEdit project file.");

            // Property names are compared ignoring case, like the serializer does when it reads them back.
            while (json.Read() && json.TokenType == JsonToken.PropertyName)
            {
                string property = (string)json.Value!;
                if (IsName(property, "assets") || IsName(property, "timelines"))
                    break; // the header is complete: everything after this is the heavy part

                if (!json.Read())
                    break;

                if (IsName(property, "format"))
                    format = json.TokenType == JsonToken.String ? (string?)json.Value : null;
                else if (IsName(property, "formatVersion"))
                    version = json.TokenType == JsonToken.Integer && json.Value is long v and >= int.MinValue and <= int.MaxValue ? (int)v : null;
                else if (IsName(property, "writtenBy"))
                    writtenBy = json.TokenType == JsonToken.String ? (string?)json.Value ?? string.Empty : string.Empty;
                else if (IsName(property, "savedAtUtc"))
                    savedAt = json.TokenType == JsonToken.String ? (string?)json.Value ?? string.Empty : string.Empty;
                else if (IsName(property, "project") && json.TokenType == JsonToken.StartObject)
                    name = ReadProjectName(json) ?? name;
                else
                    json.Skip();
            }
        }
        catch (JsonReaderException ex)
        {
            bool looksLikeOurs = LooksLikeSparky(path);
            throw new SparkyFileException(
                looksLikeOurs ? SparkyFileErrorCode.Corrupt : SparkyFileErrorCode.NotASparkyFile,
                looksLikeOurs ? "The project file is damaged or incomplete." : "This is not a SparkyEdit project file.",
                ex
            );
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new SparkyFileException(SparkyFileErrorCode.AccessDenied, $"SparkyEdit is not allowed to read '{path}'.", ex);
        }
        catch (IOException ex)
        {
            throw new SparkyFileException(SparkyFileErrorCode.AccessDenied, $"Could not read '{path}': {ex.Message}", ex);
        }

        if (!string.Equals(format, SparkyFormat.Magic, StringComparison.Ordinal))
            throw new SparkyFileException(SparkyFileErrorCode.NotASparkyFile, "This is not a SparkyEdit project file.");

        if (version == null)
            throw new SparkyFileException(SparkyFileErrorCode.Corrupt, "The project file has no version number.");

        CheckVersion(version.Value);
        return new ProjectPeek(name, savedAt, version.Value, writtenBy);
    }

    private static bool IsName(string property, string expected) => string.Equals(property, expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>Reads the "name" of the "project" object. The reader is on its StartObject and ends on its EndObject.</summary>
    private static string? ReadProjectName(JsonTextReader json)
    {
        string? name = null;
        int depth = json.Depth;
        while (json.Read())
        {
            if (json.TokenType == JsonToken.EndObject && json.Depth == depth)
                break;

            if (json.TokenType != JsonToken.PropertyName || json.Depth != depth + 1)
                continue;

            bool isName = IsName((string)json.Value!, "name");
            if (!json.Read())
                break;

            if (isName && json.TokenType == JsonToken.String)
                name = (string?)json.Value;
            else if (json.TokenType is JsonToken.StartObject or JsonToken.StartArray)
                json.Skip();
        }
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    /// <summary>Throws TooNew / TooOld for a version this build cannot read. Shared by <see cref="Read"/> and <see cref="PeekHeader"/>.</summary>
    private static void CheckVersion(int version)
    {
        if (version > SparkyFormat.CurrentVersion)
        {
            throw new SparkyFileException(
                SparkyFileErrorCode.TooNew,
                $"This project was made with a newer version of SparkyEdit (file version {version}). Update SparkyEdit to open it."
            );
        }
        if (version < SparkyFormat.OldestReadableVersion)
        {
            throw new SparkyFileException(
                SparkyFileErrorCode.TooOld,
                $"This project is too old to open (file version {version})."
            );
        }
    }

    /// <summary>Runs v(N) -> v(N+1) until the tree is at <see cref="SparkyFormat.CurrentVersion"/>.</summary>
    private static void Upgrade(JObject root, int version)
    {
        while (version < SparkyFormat.CurrentVersion)
        {
            ISparkyMigration step = Migrations.FirstOrDefault(m => m.FromVersion == version)
                ?? throw new SparkyFileException(SparkyFileErrorCode.TooOld, $"No upgrade path from file version {version}.");

            step.Apply(root);
            version++;
            // Update the existing property (whatever its casing) instead of adding a second one next to it.
            JProperty? versionProperty = root.Property("formatVersion", StringComparison.OrdinalIgnoreCase);
            if (versionProperty != null)
                versionProperty.Value = version;
            else
                root["formatVersion"] = version;
        }
    }

    private static bool LooksLikeSparky(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var buffer = new byte[512];
            int n = stream.Read(buffer, 0, buffer.Length);
            return Encoding.UTF8.GetString(buffer, 0, n).Contains($"\"{SparkyFormat.Magic}\"", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
