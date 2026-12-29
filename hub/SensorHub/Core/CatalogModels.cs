using System;
using System.Collections.Generic;
using System.Text.Json;

namespace SensorHub.Core;

public sealed class CatalogHubInfo
{
    public string LatestVersion { get; init; } = string.Empty;

    public string DownloadUrl { get; init; } = string.Empty;

    public string ReleaseNotesUrl { get; init; } = string.Empty;
}

public sealed class CatalogGameEntry
{
    public string Id { get; init; } = string.Empty;

    public string Name { get; init; } = string.Empty;

    public string Version { get; init; } = string.Empty;

    public string Description { get; init; } = string.Empty;

    public string Sha256 { get; init; } = string.Empty;

    public long SizeBytes { get; init; }

    public string DownloadUrl { get; init; } = string.Empty;

    public string ThumbnailUrl { get; init; } = string.Empty;

    public string MinHubVersion { get; init; } = "0.1.0";

    public string[] Tags { get; init; } = Array.Empty<string>();

    public string PublishedAt { get; init; } = string.Empty;
}

/// <summary>
/// Zero-reflection <see cref="Utf8JsonReader"/> / <see cref="Utf8JsonWriter"/> model for the remote catalog <c>manifest.json</c>.
/// </summary>
public sealed class CatalogManifest
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; init; } = CurrentSchemaVersion;

    public string GeneratedAt { get; init; } = string.Empty;

    public CatalogHubInfo? Hub { get; init; }

    public CatalogGameEntry[] Games { get; init; } = Array.Empty<CatalogGameEntry>();

    public static bool IsValidGameId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64)
        {
            return false;
        }

        for (int i = 0; i < id.Length; i++)
        {
            char c = id[i];
            bool ok = (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_';
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    public static bool IsValidSha256Hex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex) || hex.Length != 64)
        {
            return false;
        }

        for (int i = 0; i < hex.Length; i++)
        {
            char c = hex[i];
            bool ok = (c >= '0' && c <= '9') ||
                      (c >= 'a' && c <= 'f') ||
                      (c >= 'A' && c <= 'F');
            if (!ok)
            {
                return false;
            }
        }

        return true;
    }

    public static bool TryParse(ReadOnlySpan<byte> utf8Json, out CatalogManifest manifest, out string error)
    {
        manifest = new CatalogManifest();
        if (utf8Json.Length >= 3 && utf8Json[0] == 0xEF && utf8Json[1] == 0xBB && utf8Json[2] == 0xBF)
        {
            utf8Json = utf8Json.Slice(3);
        }

        if (utf8Json.IsEmpty)
        {
            error = "Catalog manifest JSON is empty.";
            return false;
        }

        try
        {
            int schemaVersion = CurrentSchemaVersion;
            string generatedAt = string.Empty;
            CatalogHubInfo? hub = null;
            var games = new List<CatalogGameEntry>(8);
            bool sawRootObject = false;

            var reader = new Utf8JsonReader(utf8Json, isFinalBlock: true, state: default);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                error = "Catalog manifest root must be a JSON object.";
                return false;
            }

            sawRootObject = true;
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (reader.TokenType != JsonTokenType.PropertyName)
                {
                    continue;
                }

                if (reader.ValueTextEquals("schemaVersion"u8))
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
                else if (reader.ValueTextEquals("generatedAt"u8))
                {
                    reader.Read();
                    generatedAt = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
                }
                else if (reader.ValueTextEquals("hub"u8))
                {
                    reader.Read();
                    if (reader.TokenType == JsonTokenType.StartObject)
                    {
                        hub = ParseHubInfo(ref reader);
                    }
                    else
                    {
                        reader.Skip();
                    }
                }
                else if (reader.ValueTextEquals("games"u8))
                {
                    reader.Read();
                    if (reader.TokenType != JsonTokenType.StartArray)
                    {
                        error = "Catalog manifest 'games' must be a JSON array.";
                        return false;
                    }

                    while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                    {
                        if (reader.TokenType != JsonTokenType.StartObject)
                        {
                            reader.Skip();
                            continue;
                        }

                        CatalogGameEntry entry = ParseGameEntry(ref reader);
                        if (!ValidateGameEntry(entry, out string entryErr))
                        {
                            error = entryErr;
                            return false;
                        }

                        games.Add(entry);
                    }
                }
                else
                {
                    reader.Read();
                    reader.Skip();
                }
            }

            if (!sawRootObject)
            {
                error = "Catalog manifest JSON is invalid.";
                return false;
            }

            if (schemaVersion < 1)
            {
                error = $"Unsupported catalog schemaVersion: {schemaVersion}.";
                return false;
            }

            manifest = new CatalogManifest
            {
                SchemaVersion = schemaVersion,
                GeneratedAt = generatedAt,
                Hub = hub,
                Games = games.ToArray(),
            };

            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            error = $"Malformed catalog manifest JSON: {ex.Message}";
            return false;
        }
    }

    private static CatalogHubInfo ParseHubInfo(ref Utf8JsonReader reader)
    {
        string latestVersion = string.Empty;
        string downloadUrl = string.Empty;
        string releaseNotesUrl = string.Empty;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("latestVersion"u8) || reader.ValueTextEquals("version"u8))
            {
                reader.Read();
                latestVersion = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
            }
            else if (reader.ValueTextEquals("downloadUrl"u8))
            {
                reader.Read();
                downloadUrl = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
            }
            else if (reader.ValueTextEquals("releaseNotesUrl"u8))
            {
                reader.Read();
                releaseNotesUrl = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
            }
            else
            {
                reader.Read();
                reader.Skip();
            }
        }

        return new CatalogHubInfo
        {
            LatestVersion = latestVersion,
            DownloadUrl = downloadUrl,
            ReleaseNotesUrl = releaseNotesUrl,
        };
    }

    private static CatalogGameEntry ParseGameEntry(ref Utf8JsonReader reader)
    {
        string id = string.Empty;
        string name = string.Empty;
        string version = string.Empty;
        string description = string.Empty;
        string sha256 = string.Empty;
        long sizeBytes = 0;
        string downloadUrl = string.Empty;
        string thumbnailUrl = string.Empty;
        string minHubVersion = "0.1.0";
        string publishedAt = string.Empty;
        List<string>? tags = null;

        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            if (reader.ValueTextEquals("id"u8))
            {
                reader.Read();
                id = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
            }
            else if (reader.ValueTextEquals("name"u8))
            {
                reader.Read();
                name = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
            }
            else if (reader.ValueTextEquals("version"u8))
            {
                reader.Read();
                version = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
            }
            else if (reader.ValueTextEquals("description"u8))
            {
                reader.Read();
                description = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
            }
            else if (reader.ValueTextEquals("sha256"u8))
            {
                reader.Read();
                sha256 = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim().ToLowerInvariant() : string.Empty;
            }
            else if (reader.ValueTextEquals("sizeBytes"u8))
            {
                reader.Read();
                if (reader.TokenType == JsonTokenType.Number && reader.TryGetInt64(out long sz))
                {
                    sizeBytes = sz;
                }
                else
                {
                    reader.Skip();
                }
            }
            else if (reader.ValueTextEquals("downloadUrl"u8))
            {
                reader.Read();
                downloadUrl = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
            }
            else if (reader.ValueTextEquals("thumbnailUrl"u8))
            {
                reader.Read();
                thumbnailUrl = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
            }
            else if (reader.ValueTextEquals("minHubVersion"u8))
            {
                reader.Read();
                minHubVersion = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? "0.1.0").Trim() : "0.1.0";
            }
            else if (reader.ValueTextEquals("publishedAt"u8))
            {
                reader.Read();
                publishedAt = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? string.Empty).Trim() : string.Empty;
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

        return new CatalogGameEntry
        {
            Id = id,
            Name = name,
            Version = version,
            Description = description,
            Sha256 = sha256,
            SizeBytes = sizeBytes,
            DownloadUrl = downloadUrl,
            ThumbnailUrl = thumbnailUrl,
            MinHubVersion = minHubVersion,
            Tags = tags != null ? tags.ToArray() : Array.Empty<string>(),
            PublishedAt = publishedAt,
        };
    }

    private static bool ValidateGameEntry(CatalogGameEntry entry, out string error)
    {
        if (!IsValidGameId(entry.Id))
        {
            error = $"Invalid catalog game id '{entry.Id}'.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(entry.Name))
        {
            error = $"Catalog game '{entry.Id}' is missing 'name'.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(entry.Version))
        {
            error = $"Catalog game '{entry.Id}' is missing 'version'.";
            return false;
        }

        if (!IsValidSha256Hex(entry.Sha256))
        {
            error = $"Catalog game '{entry.Id}' has invalid sha256 (must be 64 hex chars).";
            return false;
        }

        if (string.IsNullOrWhiteSpace(entry.DownloadUrl))
        {
            error = $"Catalog game '{entry.Id}' is missing 'downloadUrl'.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    public static void WriteTo(Utf8JsonWriter writer, CatalogManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(writer);
        ArgumentNullException.ThrowIfNull(manifest);

        writer.WriteStartObject();
        writer.WriteNumber("schemaVersion"u8, manifest.SchemaVersion > 0 ? manifest.SchemaVersion : CurrentSchemaVersion);
        writer.WriteString("generatedAt"u8, manifest.GeneratedAt ?? string.Empty);

        if (manifest.Hub != null)
        {
            writer.WriteStartObject("hub"u8);
            writer.WriteString("latestVersion"u8, manifest.Hub.LatestVersion ?? string.Empty);
            writer.WriteString("downloadUrl"u8, manifest.Hub.DownloadUrl ?? string.Empty);
            writer.WriteString("releaseNotesUrl"u8, manifest.Hub.ReleaseNotesUrl ?? string.Empty);
            writer.WriteEndObject();
        }

        writer.WriteStartArray("games"u8);
        if (manifest.Games != null)
        {
            for (int i = 0; i < manifest.Games.Length; i++)
            {
                CatalogGameEntry g = manifest.Games[i];
                writer.WriteStartObject();
                writer.WriteString("id"u8, g.Id);
                writer.WriteString("name"u8, g.Name);
                writer.WriteString("version"u8, g.Version);
                writer.WriteString("description"u8, g.Description ?? string.Empty);
                writer.WriteString("sha256"u8, g.Sha256);
                writer.WriteNumber("sizeBytes"u8, g.SizeBytes);
                writer.WriteString("downloadUrl"u8, g.DownloadUrl);
                writer.WriteString("thumbnailUrl"u8, g.ThumbnailUrl ?? string.Empty);
                writer.WriteString("minHubVersion"u8, g.MinHubVersion ?? "0.1.0");
                writer.WriteStartArray("tags"u8);
                if (g.Tags != null)
                {
                    for (int t = 0; t < g.Tags.Length; t++)
                    {
                        writer.WriteStringValue(g.Tags[t]);
                    }
                }

                writer.WriteEndArray();
                writer.WriteString("publishedAt"u8, g.PublishedAt ?? string.Empty);
                writer.WriteEndObject();
            }
        }

        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
