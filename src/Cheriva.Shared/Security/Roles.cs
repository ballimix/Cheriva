namespace Cheriva.Shared.Security;

/// <summary>
/// Role-based access control (RBAC) constants enforced across the Relay Server and clients.
/// </summary>
public static class Roles
{
    public const string Parent = "Parent";
    public const string ChildAgent = "ChildAgent";
}

/// <summary>
/// Authorization policy names used in ASP.NET Core and WebSocket routing.
/// </summary>
public static class PolicyNames
{
    public const string ParentOnly = "ParentOnly";
    public const string ChildAgentOnly = "ChildAgentOnly";
}
