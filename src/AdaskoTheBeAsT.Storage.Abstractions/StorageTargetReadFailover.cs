using System;

namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Describes a failover event when a read target failed and the composite moved to the next target.</summary>
public sealed record StorageTargetReadFailover(
    string TargetName,
    StorageReadRequest Request,
    Exception Exception);
