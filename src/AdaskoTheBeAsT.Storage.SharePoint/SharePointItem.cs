using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.Storage.SharePoint;

/// <summary>Selected Microsoft Graph drive-item metadata.</summary>
public sealed class SharePointItem
{
    [JsonPropertyName("id")]
    public string Id { get; init; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("size")]
    public long? Size { get; init; }

    [JsonPropertyName("eTag")]
    public string? ETag { get; init; }

    [JsonPropertyName("webUrl")]
    public Uri? WebUrl { get; init; }

    [JsonPropertyName("file")]
    public SharePointFile? File { get; init; }

    [JsonPropertyName("folder")]
    public JsonElement? Folder { get; init; }

    public bool IsFolder => Folder.HasValue;
}
