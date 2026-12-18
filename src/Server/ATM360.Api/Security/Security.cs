using System.Security.Claims;
using Atm360.Server.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Atm360.Api.Security;

public static class Roles
{
    public const string Viewer = "Viewer";
    public const string Operator = "Operator";
    public const string Supervisor = "Supervisor";
    public const string Administrator = "Administrator";
    public const string Auditor = "Auditor";

    /// <summary>Permission to read journal content (<c>Ej.Read</c>). Held only by an explicit grant: no other role includes it, Administrator included. Used together with Supervisor, never alone.</summary>
    public const string EjReader = "EjReader";

    /// <summary>Administrator contains Supervisor contains Operator contains Viewer. Auditor is read-only, so it ranks with Viewer for the data this API serves.</summary>
    public static int Rank(string role) => role switch
    {
        Viewer => 1,
        Auditor => 1,
        Operator => 2,
        Supervisor => 3,
        Administrator => 4,
        _ => 0,
    };
}

public static class Policies
{
    public const string Viewer = "atm360.viewer";
    public const string Operator = "atm360.operator";
    public const string Supervisor = "atm360.supervisor";
    public const string FleetAdministrator = "atm360.fleetadmin";
    public const string Agent = "atm360.agent";
    public const string EjRead = "atm360.ej.read";

    public const string UserScheme = "Bearer";
    public const string AgentScheme = "AgentCertificate";
}

public sealed class MinimumRoleRequirement(int minimumRank) : IAuthorizationRequirement
{
    public int MinimumRank { get; } = minimumRank;
}

public sealed class ExactRoleRequirement(string role) : IAuthorizationRequirement
{
    public string Role { get; } = role;
}

/// <summary>Succeeds only when the caller's token carries exactly this role. Rank does not matter and nothing inherits it.</summary>
public sealed class ExactRoleHandler(IOptions<ApiOptions> options) : AuthorizationHandler<ExactRoleRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, ExactRoleRequirement requirement)
    {
        if (context.User.FindAll(options.Value.Auth.RoleClaim).Any(c => string.Equals(c.Value, requirement.Role, StringComparison.Ordinal)))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

public sealed class MinimumRoleHandler(IOptions<ApiOptions> options) : AuthorizationHandler<MinimumRoleRequirement>
{
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context, MinimumRoleRequirement requirement)
    {
        var claim = options.Value.Auth.RoleClaim;
        var best = context.User.FindAll(claim).Select(c => Roles.Rank(c.Value)).DefaultIfEmpty(0).Max();
        if (best >= requirement.MinimumRank)
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Which ATMs a caller may see. Deny by default: no claims means nothing is visible. A region or vendor claim narrows to those values; both
/// together must both match. The scope claim "all" lifts the restriction. Every query goes through <see cref="VisibleAtmIds"/>, so there is
/// one place where this rule lives.
/// </summary>
public sealed class ScopeContext
{
    public static ScopeContext None { get; } = new(false, [], []);

    public bool All { get; }

    public IReadOnlySet<string> Regions { get; }

    public IReadOnlySet<byte> Vendors { get; }

    public ScopeContext(bool all, IEnumerable<string> regions, IEnumerable<byte> vendors)
    {
        All = all;
        Regions = new HashSet<string>(regions, StringComparer.OrdinalIgnoreCase);
        Vendors = new HashSet<byte>(vendors);
    }

    public bool HasAnyAccess => All || Regions.Count > 0 || Vendors.Count > 0;

    public bool IsRegionRestricted => !All && Regions.Count > 0;

    public bool IsVendorRestricted => !All && Vendors.Count > 0;

    public static readonly IReadOnlyDictionary<string, byte> VendorNames = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase)
    {
        ["Unknown"] = 0, ["DieboldNixdorf"] = 1, ["DN"] = 1, ["NCR"] = 2, ["Hyosung"] = 3, ["GRG"] = 4, ["OKI"] = 5, ["GenericXfs"] = 6,
    };

    public static ScopeContext From(ClaimsPrincipal user, AuthOptions o)
    {
        var all = user.FindAll(o.AllScopeClaim).Any(c => string.Equals(c.Value, "true", StringComparison.OrdinalIgnoreCase));
        var regions = user.FindAll(o.RegionClaim).Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v));
        var vendors = new List<byte>();
        foreach (var c in user.FindAll(o.VendorClaim))
        {
            if (VendorNames.TryGetValue(c.Value, out var v) || byte.TryParse(c.Value, out v))
            {
                vendors.Add(v);
            }
        }

        return new ScopeContext(all, regions, vendors);
    }

    public bool Allows(string region, byte vendorType) =>
        All || (HasAnyAccess
            && (Regions.Count == 0 || Regions.Contains(region))
            && (Vendors.Count == 0 || Vendors.Contains(vendorType)));

    /// <summary>The ids of active ATMs this scope may see, as a subquery to use with <c>Contains</c>.</summary>
    public IQueryable<int> VisibleAtmIds(Atm360DbContext db)
    {
        var atms = db.Atms.AsNoTracking().Where(a => a.IsActive);
        if (All)
        {
            return atms.Select(a => a.AtmId);
        }

        if (!HasAnyAccess)
        {
            return atms.Where(_ => false).Select(a => a.AtmId);
        }

        var regions = Regions.ToList();
        var vendors = Vendors.ToList();
        if (regions.Count > 0)
        {
            atms = atms.Where(a => regions.Contains(a.Region));
        }

        if (vendors.Count > 0)
        {
            atms = atms.Where(a => vendors.Contains(a.Vendor.VendorType));
        }

        return atms.Select(a => a.AtmId);
    }

    public string Signature => All ? "*" : $"r={string.Join(',', Regions.Order())};v={string.Join(',', Vendors.Order())}";
}

public static class UserExtensions
{
    public static string ActorName(this ClaimsPrincipal user, AuthOptions o) =>
        user.FindFirstValue(o.UserNameClaim) ?? user.FindFirstValue("name") ?? user.FindFirstValue("sub") ?? "unknown";
}
