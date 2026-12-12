using System;
using System.Globalization;
using System.Linq;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>
/// Shared object-key validation and prefix normalization helpers used by all storage backends.
/// Rejects empty keys, control characters, path-traversal segments, backslashes, leading slashes, and overly long keys.
/// </summary>
public static class StorageObjectKeyValidator
{
    public const int DefaultMaxKeyLength = 1024;

    public static string ValidateAndNormalize(
        string storeName,
        string? objectKey,
        int maxLength = DefaultMaxKeyLength)
    {
        if (string.IsNullOrWhiteSpace(objectKey))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "ObjectKey cannot be empty or whitespace.",
                storeName: storeName,
                objectKey: objectKey ?? string.Empty);
        }

        var normalized = objectKey.Trim();
        if (normalized.Length > maxLength)
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"ObjectKey exceeds maximum length of {maxLength} characters."),
                storeName: storeName,
                objectKey: normalized);
        }

#pragma warning disable MA0001 // StartsWith(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        if (normalized.StartsWith('/')
#pragma warning restore MA0001
            || normalized.Contains('\\', StringComparison.Ordinal))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "ObjectKey must be a relative forward-slash key without leading '/' or backslashes.",
                storeName: storeName,
                objectKey: normalized);
        }

        if (normalized.Any(char.IsControl))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "ObjectKey cannot contain control characters.",
                storeName: storeName,
                objectKey: normalized);
        }

        var segments = normalized.Split('/');
        if (segments.Any(static segment =>
                segment.Length == 0
                || string.Equals(segment, ".", StringComparison.Ordinal)
                || string.Equals(segment, "..", StringComparison.Ordinal)))
        {
            throw new StorageException(
                StorageError.InvalidObjectKey,
                "ObjectKey cannot contain empty or relative traversal segments ('.' or '..').",
                storeName: storeName,
                objectKey: normalized);
        }

        return normalized;
    }

    public static string ValidateHexGuidKey(
        string storeName,
        string? objectKey)
    {
        if (objectKey is not null
            && Guid.TryParseExact(objectKey, "N", out var parsed)
            && string.Equals(parsed.ToString("N"), objectKey, StringComparison.Ordinal))
        {
            return objectKey;
        }

        throw new StorageException(
            StorageError.InvalidObjectKey,
            "Expected a 32-character lowercase hexadecimal GUID object key.",
            storeName: storeName,
            objectKey: objectKey ?? string.Empty);
    }

    public static string ApplyPrefix(
        string? prefix,
        string normalizedKey)
    {
        if (string.IsNullOrWhiteSpace(prefix))
        {
            return normalizedKey;
        }

        var cleanPrefix = prefix.Trim().Trim('/');
        if (cleanPrefix.Length == 0)
        {
            return normalizedKey;
        }

        var prefixWithSlash = $"{cleanPrefix}/";
        return normalizedKey.StartsWith(prefixWithSlash, StringComparison.Ordinal)
            ? normalizedKey
            : string.Concat(prefixWithSlash, normalizedKey);
    }

    public static string NormalizeAbsoluteDirectory(
        string value,
        string providerName,
        string? paramName = null)
    {
        var resolvedParamName = paramName ?? nameof(value);
        if (value is null)
        {
            throw new ArgumentNullException(resolvedParamName);
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("Value cannot be empty or whitespace.", resolvedParamName);
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(providerName);
#pragma warning disable MA0001 // StartsWith(char) is ordinal and net10.0 has no (char, StringComparison) overload.
        if (!value.StartsWith('/')
#pragma warning restore MA0001
            || value.Contains('\0', StringComparison.Ordinal)
            || value.Contains('\\', StringComparison.Ordinal)
            || value.Split('/')
                .Any(static segment =>
                    string.Equals(segment, ".", StringComparison.Ordinal)
                    || string.Equals(segment, "..", StringComparison.Ordinal)))
        {
            throw new ArgumentException($"Configure a private absolute {providerName} directory.", resolvedParamName);
        }

        return value.TrimEnd('/');
    }
}
