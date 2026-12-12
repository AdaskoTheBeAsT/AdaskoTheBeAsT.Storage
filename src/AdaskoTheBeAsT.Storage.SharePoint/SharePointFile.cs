using System.Text.Json.Serialization;

namespace AdaskoTheBeAsT.Storage.SharePoint;

/// <summary>Selected file metadata reported by Microsoft Graph.</summary>
public sealed record SharePointFile(
    [property: JsonPropertyName("mimeType")]
    string? MimeType);
