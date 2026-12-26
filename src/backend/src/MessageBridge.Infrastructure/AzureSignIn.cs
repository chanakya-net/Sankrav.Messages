using Azure.Core;
using Azure.Identity;

namespace MessageBridge.Infrastructure;

// On the cluster Kubernetes writes a token file. Without one, the app uses the identity that Azure gives its host.
internal static class AzureSignIn
{
    internal static TokenCredential Create() => For(Environment.GetEnvironmentVariable("AZURE_FEDERATED_TOKEN_FILE"));

    internal static TokenCredential For(string? tokenFile) => string.IsNullOrEmpty(tokenFile)
        ? new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned)
        : new WorkloadIdentityCredential(new WorkloadIdentityCredentialOptions { TokenFilePath = tokenFile });
}
