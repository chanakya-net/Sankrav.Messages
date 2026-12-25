using Azure.Identity;
using Shouldly;

namespace MessageBridge.Infrastructure.Tests;

public sealed class AzureSignInTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Container_Apps_uses_the_identity_of_the_app(string? tokenFile) =>
        AzureSignIn.For(tokenFile).ShouldBeOfType<ManagedIdentityCredential>();

    [Fact]
    public void Cluster_uses_the_token_file() =>
        AzureSignIn.For("/var/run/secrets/azure/token").ShouldBeOfType<WorkloadIdentityCredential>();
}
