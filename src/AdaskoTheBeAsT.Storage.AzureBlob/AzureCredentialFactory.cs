using Azure.Core;
using Azure.Identity;

namespace AdaskoTheBeAsT.Storage.AzureBlob;

internal static class AzureCredentialFactory
{
    public static TokenCredential Create(
        TokenCredential? explicitCredential,
        string? managedIdentityClientId) =>
        explicitCredential
        ?? (!string.IsNullOrWhiteSpace(managedIdentityClientId)
            ? new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(managedIdentityClientId.Trim()))
            : new DefaultAzureCredential());
}
