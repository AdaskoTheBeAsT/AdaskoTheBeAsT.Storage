using System;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Describes a non-fatal target failure observed under <see cref="StorageWritePolicy.PrimaryRequired"/> or <see cref="StorageWritePolicy.Quorum"/>.</summary>
public sealed record StorageTargetWriteFailure(
    string TargetName,
    StorageWriteRequest Request,
    Exception Exception);
