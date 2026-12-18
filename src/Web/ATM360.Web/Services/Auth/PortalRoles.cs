using System.Security.Claims;

namespace Atm360.Web.Services.Auth;

/// <summary>
/// The portal does not define roles. It reads the roles the ATM360 API already enforces (Viewer, Operator, Supervisor, Administrator, Auditor) and only
/// ranks them the same way the API does, to hide controls the API would refuse. The API remains the authority on every call.
/// </summary>
public static class PortalRoles
{
    public const string Viewer = "Viewer";
    public const string Operator = "Operator";
    public const string Supervisor = "Supervisor";
    public const string Administrator = "Administrator";
    public const string Auditor = "Auditor";

    /// <summary>Separate grant to read journal content. Not part of the rank order and not included in any other role. Display only: the API enforces it.</summary>
    public const string EjReader = "EjReader";

    public static bool HoldsEjReader(ClaimsPrincipal user) => user.FindAll(RoleClaim).Any(c => string.Equals(c.Value, EjReader, StringComparison.Ordinal));

    public const string RoleClaim = "roles";

    public static int Rank(string role) => role switch
    {
        Viewer or Auditor => 1,
        Operator => 2,
        Supervisor => 3,
        Administrator => 4,
        _ => 0,
    };

    public static int BestRank(ClaimsPrincipal user) => user.FindAll(RoleClaim).Select(c => Rank(c.Value)).DefaultIfEmpty(0).Max();

    /// <summary>How the requested business names map onto the existing roles. Display only.</summary>
    public static string BusinessName(string role) => role switch
    {
        Administrator => "Administrator",
        Supervisor => "Operations Manager",
        Operator => "Monitoring Operator / Support Engineer",
        Viewer => "Read-Only Viewer",
        Auditor => "Auditor (read-only)",
        _ => role,
    };
}

public static class PortalPolicies
{
    public const string Viewer = "portal.viewer";
    public const string Operator = "portal.operator";
    public const string Supervisor = "portal.supervisor";
    public const string Administrator = "portal.administrator";
    public const string EjRead = "portal.ejread";
}
