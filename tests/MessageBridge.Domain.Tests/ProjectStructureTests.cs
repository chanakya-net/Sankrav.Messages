namespace MessageBridge.Domain.Tests;

[Trait("Category", "Unit")]
public class ProjectStructureTests
{
    [Fact]
    public void Domain_Should_Be_Valid_Assembly()
    {
        var domainType = typeof(MessageBridge.Domain.ValueObjects.MessageId);
        Assert.NotNull(domainType.Assembly);
        Assert.Equal("MessageBridge.Domain", domainType.Assembly.GetName().Name);
    }
}
