namespace MessageBridge.Application;

public enum Capability
{
    Session, Templates, Author, Review, Summaries, People, Administration, Finance, Publication, Delivery, Test, Reports, Provider
}

public static class OperatorPermissions
{
    public static bool Allows(string? role, Capability capability) => capability switch
    {
        Capability.Session or Capability.Templates or Capability.Author or Capability.Review or Capability.Summaries =>
            role is "Admin" or "TemplateManager",
        Capability.People or Capability.Administration or Capability.Finance or Capability.Publication or Capability.Delivery
            or Capability.Test or Capability.Reports or Capability.Provider => role == "Admin",
        _ => false
    };

    public static string[] Names(string? role) =>
        Enum.GetValues<Capability>().Where(c => Allows(role, c)).Select(c => c.ToString()).ToArray();
}
