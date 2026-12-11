using Atm360.Api.Security;
using Atm360.Integrations;

namespace Atm360.Api.Endpoints;

/// <summary>Read-only view of the outbound integrations: per connector counters and the dead-letter list. Mapped only when integrations are on. It never shows addresses or secrets.</summary>
public static class IntegrationEndpoints
{
    public static void MapIntegrationEndpoints(this IEndpointRouteBuilder api)
    {
        var g = api.MapGroup("/operations/integrations").WithTags("Remote operations");
        g.MapGet("/status", (IntegrationDispatcher d) => TypedResults.Ok(d.Status())).RequireAuthorization(Policies.Supervisor).WithName("GetIntegrationStatus");
        g.MapGet("/dead-letters", (IntegrationDispatcher d) => TypedResults.Ok(d.DeadLetters)).RequireAuthorization(Policies.Supervisor).WithName("GetIntegrationDeadLetters");
    }
}
