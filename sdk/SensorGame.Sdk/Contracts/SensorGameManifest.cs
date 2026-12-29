using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace SensorGame.Sdk.Contracts;

/// <summary>
/// Declarative <c>game.json</c> plugin manifest schema shared between SensorHub, catalog tooling, and game plugins.
/// Parsed and serialized with zero reflection via <see cref="Utf8JsonReader"/> / <see cref="Utf8JsonWriter"/>.
/// </summary>
public sealed class SensorGameManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Version { get; init; } = "0.1.0";

    public string Description { get; init; } = string.Empty;

    public string EntryType { get; init; } = string.Empty;

    public string MinHubVersion { get; init; } = "0.1.0";

    public string Author { get; init; } = string.Empty;

    public string[] Tags { get; init; } = Array.Empty<string>();

    public string Thumbnail { get; init; } = string.Empty;

    public static bool Validate(SensorGameManifest? manifest, out string error)
    {
        if (manifest == null)
        {
            error = "Manifest is null.";
            return false;
        }

        if (manifest.SchemaVersion < 1)
        {
            error = $"Invalid schemaVersion: {manifest.SchemaVersion}.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(manifest.Id))
        {
            error = "Manifest 'id' is required.";
            return false;
        }

        for (int i = 0; i < manifest.Id.Length; i++)
        {
            char c = manifest.Id[i];
            bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
            if (!ok)
            {
                error = $"Manifest 'id' contains invalid character '{c}' (use lowercase a-z, 0-9, '-', '_').";
                return false;
            }
        }

        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            error = "Manifest 'name' is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(manifest.Version))
        {
            error = "Manifest 'version' is required.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(manifest.EntryType))
        {
            error = "Manifest 'entryType' is required.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static bool TryLoadFromFile(string path, out SensorGameManifest manifest, out string error)
    {
        manifest = new SensorGameManifest();
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"Manifest file not found: {path}";
            return false;
        }

        try
        {
            byte[] bytes = File.ReadAllBytes(path);
            return TryParse(bytes, out manifest, out error);
        }
        catch (Exception ex)
        {
            error = $"Failed to read manifest '{path}': {ex.Message}";
            return false;
        }
    }

    public static bool TryParse(ReadOnlySpan<byte> utf8Json, out SensorGameManifest manifest, out string error)
    {
        manifest = new SensorGameManifest();
        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            utf8Json = utf8Json.Slice(3);
        }

        if (utf8Json.IsEmpty)
        {
            error = "Manifest JSON is empty.";
            return false;
        }

        try
        {
            int schemaVersion = CurrentSchemaVersion;
            string id = string.Empty;
            string name = string.Empty;
            string version = "0.1.0";
            string description = string.Empty;
            string entryType = string.Empty;
            string minHubVersion = "0.1.0";
            string author = string.Empty;
            string thumbnail = string.Empty;
            List<string>? tags = null;

            var reader = new Utf8JsonReader(utf8Json, isFinalBlock: true, state: default);
            while (reader.Read())
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("schemaVersion"u8) || reader.ValueTextEquals("schema_version"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt32(out int sv))
                    {
                        schemaVersion = sv;
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("id"u8))
                {
                    reader.Read();
                    id = (reader.GetString() ?? string.Empty).Trim();
                }
                else if (reader.ValueTextEquals("name"u8))
                {
                    reader.Read();
                    name = (reader.GetString() ?? string.Empty).Trim();
                }
                else if (reader.ValueTextEquals("version"u8))
                {
                    reader.Read();
                    version = (reader.GetString() ?? string.Empty).Trim();
                }
                else if (reader.ValueTextEquals("description"u8))
                {
                    reader.Read();
                    description = (reader.GetString() ?? string.Empty).Trim();
                }
                else if (reader.ValueTextEquals("entryType"u8) || reader.ValueTextEquals("entry_type"u8))
                {
                    reader.Read();
                    entryType = (reader.GetString() ?? string.Empty).Trim();
                }
                else if (reader.ValueTextEquals("minHubVersion"u8) || reader.ValueTextEquals("min_hub_version"u8))
                {
                    reader.Read();
                    minHubVersion = (reader.GetString() ?? string.Empty).Trim();
                }
                else if (reader.ValueTextEquals("author"u8))
                {
                    reader.Read();
                    author = (reader.GetString() ?? string.Empty).Trim();
                }
                else if (reader.ValueTextEquals("thumbnail"u8))
                {
                    reader.Read();
                    thumbnail = (reader.GetString() ?? string.Empty).Trim();
                }
                else if (reader.ValueTextEquals("tags"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.StartArray)
                    {
                        tags ??= new List<string>(4);
                        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                        {
                            if (reader.TokenType == JsonTokenType.String)
                            {
                                string? t = reader.GetString();
                                if (!string.IsNullOrWhiteSpace(t))
                                {
                                    tags.Add(t.Trim());
                                }
                            }
                            else
                            {
                                reader.Skip();
                            }
                        }
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            manifest = new SensorGameManifest
            {
                SchemaVersion = schemaVersion,
                Id = id,
                Name = name,
                Version = version,
                Description = description,
                EntryType = entryType,
                MinHubVersion = minHubVersion,
                Author = author,
                Tags = tags != null ? tags.ToArray() : Array.Empty<string>(),
                Thumbnail = thumbnail,
            };

            return Validate(manifest, out error);
        }
        catch (Exception ex)
        {
            error = $"Malformed manifest JSON: {ex.Message}";
            return false;
        }
    }

    public static void WriteTo(Utf8JsonWriter writer, SensorGameManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(manifest);

        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion"u8, manifest.SchemaVersion > 0 ? manifest.SchemaVersion : CurrentSchemaVersion);
        writer.WriteString("id"u8, manifest.Id);
        writer.WriteString("name"u8, manifest.Name);
        writer.WriteString("version"u8, manifest.Version);
        writer.WriteString("description"u8, manifest.Description);
        writer.WriteString("entryType"u8, manifest.EntryType);
        writer.WriteString("minHubVersion"u8, manifest.MinHubVersion);
        writer.WriteString("author"u8, manifest.Author);

        writer.WriteStartArray("tags"u8);
        if (manifest.Tags != null)
        {
            for (int i = 0; i < manifest.Tags.Length; i++)
            {
                if (!string.IsNullOrWhiteSpace(manifest.Tags[i]))
                {
                    writer.WriteStringValue(manifest.Tags[i]);
                }
            }
        }

        writer.WriteEndArray();
        writer.WriteString("thumbnail"u8, manifest.Thumbnail);
        writer.WriteEndObject();
    }

    public static void SaveToFile(string path, SensorGameManifest manifest)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(manifest);

        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var buffer = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true }))
        {
            WriteTo(writer, manifest);
        }

        string tmpPath = path + ".tmp";
        using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 4096, FileOptions.WriteThrough))
        {
            fs.Write(buffer.WrittenSpan);
            fs.Flush(flushToDisk: true);
        }

        File.Move(tmpPath, path, overwrite: true);
    }
}
