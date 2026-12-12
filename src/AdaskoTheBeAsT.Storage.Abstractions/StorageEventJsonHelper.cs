using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace AdaskoTheBeAsT.Storage.Abstractions;

internal static class StorageEventJsonHelper
{
    public static string? ResolveStoreName(
        string containerOrBucketName,
        string? defaultStoreName,
        IReadOnlyDictionary<string, string>? mappings)
    {
        if (mappings is not null)
        {
            var matched = mappings
                .Where(pair =>
                    string.Equals(pair.Key, containerOrBucketName, StringComparison.OrdinalIgnoreCase)
                    && !string.IsNullOrWhiteSpace(pair.Value))
                .Select(static pair => pair.Value.Trim())
                .FirstOrDefault();
            if (matched is not null)
            {
                return matched;
            }
        }

        return !string.IsNullOrWhiteSpace(defaultStoreName) ? defaultStoreName.Trim() : null;
    }

    public static string? GetOptionalString(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop)
            || prop.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var value = prop.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public static long? GetOptionalInt64(
        JsonElement element,
        string propertyName) =>
        element.TryGetProperty(propertyName, out var prop)
        && prop.ValueKind == JsonValueKind.Number
        && prop.TryGetInt64(out var parsed)
            ? parsed
            : null;

    public static string? GetOptionalStringOrNumber(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.String)
        {
            var str = prop.GetString();
            return string.IsNullOrWhiteSpace(str) ? null : str.Trim();
        }

        if (prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt64(out var num))
        {
            return num.ToString(CultureInfo.InvariantCulture);
        }

        return null;
    }

    public static long? GetOptionalInt64OrNumericString(
        JsonElement element,
        string propertyName)
    {
        if (!element.TryGetProperty(propertyName, out var prop))
        {
            return null;
        }

        if (prop.ValueKind == JsonValueKind.Number
            && prop.TryGetInt64(out var parsed))
        {
            return parsed;
        }

        if (prop.ValueKind == JsonValueKind.String
            && long.TryParse(prop.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStr))
        {
            return parsedStr;
        }

        return null;
    }
}
