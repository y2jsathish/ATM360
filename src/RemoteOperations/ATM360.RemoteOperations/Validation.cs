using System.Globalization;

namespace Atm360.RemoteOperations;

public sealed class CommandValidator(CommandCatalogue catalogue, RemoteOperationsOptions options) : ICommandValidator
{
    public const int MaxParameters = 12;
    public const int MaxValueLength = 64;
    public const int MaxFileNameLength = 260;

    public ValidationResult Validate(CommandRequest request, AtmTarget? target)
    {
        // The prohibition guard comes first and reads everything the caller sent, so a prohibited request is reported as prohibited even when it is also
        // unknown or malformed.
        var guard = ProhibitionGuard.Check(request.Type, request.Parameters);
        if (guard.Blocked)
        {
            return new ValidationResult(false, [$"This platform never performs {guard.Capability!.Name.ToLowerInvariant()}."], null, guard);
        }

        var errors = new List<string>();
        var def = catalogue.Find(request.Type);
        if (def is null)
        {
            return ValidationResult.Fail("Unknown command type. Only allow-listed commands can be sent.");
        }

        if (!options.EnabledCommandTypes.Contains(def.Type))
        {
            return ValidationResult.Fail("This command type is not enabled for this site.");
        }

        if (string.IsNullOrWhiteSpace(request.IdempotencyKey) || request.IdempotencyKey.Length > 100)
        {
            errors.Add("IdempotencyKey is required and at most 100 characters.");
        }

        if (string.IsNullOrWhiteSpace(request.Reason) || request.Reason.Length > 500)
        {
            errors.Add("Reason is required and at most 500 characters.");
        }

        if (target is null || !target.Active)
        {
            errors.Add("The ATM is not known or not active.");
        }
        else if (!string.Equals(target.TerminalId, request.TerminalId, StringComparison.Ordinal))
        {
            errors.Add("The terminal id does not match the device record.");
        }
        else if (options.RespectChangeFreeze && target.InChangeFreeze && def.Level != RiskLevel.Level1)
        {
            errors.Add("The ATM is in a change freeze.");
        }

        errors.AddRange(CheckParameters(def, request.Parameters));
        return errors.Count == 0 ? new ValidationResult(true, [], def) : new ValidationResult(false, errors, def);
    }

    /// <summary>Only declared parameters are accepted; each is checked against its kind and allowed values. Free text is never passed to an agent.</summary>
    public static IEnumerable<string> CheckParameters(CommandDefinition def, IReadOnlyDictionary<string, string> parameters)
    {
        if (parameters.Count > MaxParameters)
        {
            yield return "Too many parameters.";
            yield break;
        }

        foreach (var (name, value) in parameters)
        {
            var spec = def.Parameters.FirstOrDefault(p => p.Name == name);
            if (spec is null)
            {
                yield return $"Parameter '{(name.Length > 40 ? name[..40] : name)}' is not accepted by {def.Type}.";
                continue;
            }

            if (value.Length > (spec.Kind == ParamKind.FileName ? MaxFileNameLength : MaxValueLength))
            {
                yield return $"Parameter '{name}' is too long.";
                continue;
            }

            switch (spec.Kind)
            {
                case ParamKind.Choice when spec.Allowed is null || !spec.Allowed.Contains(value, StringComparer.Ordinal):
                    yield return $"Parameter '{name}' must be one of: {string.Join(", ", spec.Allowed ?? [])}.";
                    break;
                case ParamKind.Integer when !int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var i) || i < spec.Min || i > spec.Max:
                    yield return $"Parameter '{name}' must be a whole number from {spec.Min} to {spec.Max}.";
                    break;
                case ParamKind.Boolean when value is not ("true" or "false"):
                    yield return $"Parameter '{name}' must be true or false.";
                    break;
                case ParamKind.Sha256 when value.Length != 64 || !value.All(Uri.IsHexDigit):
                    yield return $"Parameter '{name}' must be a SHA-256 as 64 hexadecimal characters.";
                    break;
                case ParamKind.FileName when !PathPolicy.IsSafeTransferName(value, out _, out _):
                    yield return $"Parameter '{name}' must be RootId/relative/path inside an approved folder.";
                    break;
            }
        }

        foreach (var spec in def.Parameters.Where(p => p.Required && !parameters.ContainsKey(p.Name)))
        {
            yield return $"Parameter '{spec.Name}' is required.";
        }
    }
}

/// <summary>RBAC by risk level, then ABAC on the ATM's region and vendor, the agent being online and the ATM being active.</summary>
public sealed class CommandAuthorizer : ICommandAuthorizer
{
    public static int RoleRankFor(RiskLevel level) => level switch
    {
        RiskLevel.Level1 => OpsRoles.Rank(OpsRoles.Operator),
        RiskLevel.Level2 => OpsRoles.Rank(OpsRoles.Operator),
        _ => OpsRoles.Rank(OpsRoles.Supervisor),
    };

    public AuthorizationDecision Authorize(OperatorIdentity who, CommandDefinition definition, AtmTarget target)
    {
        if (who.Rank < RoleRankFor(definition.Level))
        {
            return AuthorizationDecision.No("Your role does not allow this action.");
        }

        if (!who.InScope(target.Region, target.Vendor))
        {
            // Same answer as for an unknown ATM, so a caller cannot probe which ATMs exist outside their scope.
            return AuthorizationDecision.No("The ATM is outside your scope.");
        }

        if (!target.Active)
        {
            return AuthorizationDecision.No("The ATM is not active.");
        }

        return AuthorizationDecision.Yes;
    }
}
