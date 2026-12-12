using System;
using System.Collections.Generic;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Time-limited presigned upload target returned by backends implementing <see cref="IPresignedUploadStorage"/>.</summary>
public sealed record PresignedUploadTarget(
    Uri UploadUri,
    string HttpMethod,
    DateTimeOffset ExpiresAtUtc,
    IReadOnlyDictionary<string, string> RequiredHeaders);
