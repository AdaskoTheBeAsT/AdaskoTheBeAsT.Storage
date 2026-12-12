namespace AdaskoTheBeAsT.Storage.Abstractions;

/// <summary>Determines how <see cref="CompositeWriteStorage"/> evaluates partial success and failure across targets.</summary>
public enum StorageWritePolicy
{
    AllMustSucceed,
    PrimaryRequired,
    Quorum,
}
