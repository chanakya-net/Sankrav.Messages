using Azure.Core;
using Azure.Identity;

namespace MessageBridge.Infrastructure;

// Container Apps gives each app an identity of its own. On the cluster Kubernetes writes a token file instead.
internal static class AzureSignIn
{
    internal static TokenCredential Create() => For(Environment.GetEnvironmentVariable("AZURE_FEDERATED_TOKEN_FILE"));

    internal static TokenCredential For(string? tokenFile) => string.IsNullOrEmpty(tokenFile)
        ? new ManagedIdentityCredential(ManagedIdentityId.SystemAssigned)
        : new WorkloadIdentityCredential(new WorkloadIdentityCredentialOptions { TokenFilePath = tokenFile });
}
