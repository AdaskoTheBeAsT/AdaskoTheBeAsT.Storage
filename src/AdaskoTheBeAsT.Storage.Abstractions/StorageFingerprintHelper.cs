using System;
using System.Linq;
using System.Security.Cryptography;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Shared SHA-256 certificate and host-key fingerprint parsing helpers.</summary>
public static class StorageFingerprintHelper
{
    public static byte[] ParseSha256(
        string fingerprint,
        bool allowHex,
        string errorMessage,
        string? paramName = null)
    {
        var resolvedParamName = paramName ?? nameof(fingerprint);
        if (string.IsNullOrWhiteSpace(fingerprint))
        {
            throw new ArgumentException("Fingerprint cannot be null or whitespace.", resolvedParamName);
        }

        var trimmed = fingerprint.Trim();
        if (trimmed.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[7..].Trim();
        }

        if (allowHex)
        {
            var hexCandidate = trimmed.Replace(":", string.Empty, StringComparison.Ordinal);
            if (hexCandidate.Length == SHA256.HashSizeInBytes * 2
                && hexCandidate.All(Uri.IsHexDigit))
            {
                return Convert.FromHexString(hexCandidate);
            }
        }

        var padded = trimmed.PadRight(((trimmed.Length + 3) / 4) * 4, '=');
        var bytes = Convert.FromBase64String(padded);
        if (bytes.Length != SHA256.HashSizeInBytes)
        {
            throw new ArgumentException(errorMessage, resolvedParamName);
        }

        return bytes;
    }
}
