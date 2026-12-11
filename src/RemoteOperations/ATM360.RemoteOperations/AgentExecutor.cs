namespace Atm360.RemoteOperations;

/// <summary>Handlers the agent can run. A handler is accepted only if its type is in the catalogue and clear of the prohibition guard, so a plug-in cannot add a financial or customer function.</summary>
public sealed class CommandHandlerRegistry
{
    private readonly Dictionary<string, ICommandHandler> _handlers = new(StringComparer.Ordinal);

    public CommandHandlerRegistry(CommandCatalogue catalogue, IEnumerable<ICommandHandler> handlers)
    {
        foreach (var h in handlers)
        {
            var g = ProhibitionGuard.CheckText(h.CommandType);
            var g2 = ProhibitionGuard.CheckText(h.GetType().Name);
            if (g.Blocked || g2.Blocked)
            {
                throw new InvalidOperationException($"Handler {h.GetType().Name} for '{h.CommandType}' names a prohibited capability and is refused.");
            }

            if (catalogue.Find(h.CommandType) is null)
            {
                throw new InvalidOperationException($"Handler {h.GetType().Name} is for '{h.CommandType}', which is not in the command catalogue.");
            }

            if (!_handlers.TryAdd(h.CommandType, h))
            {
                throw new InvalidOperationException($"Two handlers are registered for '{h.CommandType}'.");
            }
        }
    }

    public ICommandHandler? Find(string type) => _handlers.GetValueOrDefault(type);

    public IReadOnlyCollection<string> Types => _handlers.Keys;
}

public enum ExecutionStatus
{
    Completed,
    Failed,
    Rejected,

    /// <summary>The command was valid but the server did not confirm acceptance, so nothing ran. The server will offer it again.</summary>
    Skipped,
}

public sealed record ExecutionResult(ExecutionStatus Status, string? Summary = null, string? Error = null);

/// <summary>
/// Runs on the ATM. It trusts nothing it is handed: it verifies the signature, the terminal, the expiry and the catalogue entry itself, repeats the
/// prohibition check, refuses a command id it has already run (replay), and only then looks for a handler. A correctly signed envelope for a prohibited
/// command is still refused here, so a compromised gateway cannot turn the agent into a cash or card tool.
/// </summary>
public sealed class AgentCommandExecutor(
    string terminalId,
    CommandCatalogue catalogue,
    CommandHandlerRegistry handlers,
    SigningKeyRing keys,
    TimeProvider time,
    int maxRepeatAttempts = 3)
{
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(2);
    private readonly HashSet<Guid> _seen = [];
    private readonly Lock _gate = new();

    /// <param name="signed">The envelope as received.</param>
    /// <param name="ct">Cancels the run.</param>
    /// <param name="beforeRun">Called after every check has passed and just before the handler runs; the agent tells the server the command is accepted and starting. Returning false stops the run.</param>
    public async Task<ExecutionResult> ExecuteAsync(SignedEnvelope signed, CancellationToken ct, Func<Task<bool>>? beforeRun = null)
    {
        var env = signed.Envelope;
        var verify = keys.Verify(signed, terminalId, time.GetUtcNow(), ClockSkew);
        if (verify != VerifyOutcome.Valid)
        {
            return new ExecutionResult(ExecutionStatus.Rejected, Error: $"Envelope refused: {verify}.");
        }

        var guard = ProhibitionGuard.Check(env.Type, env.Parameters);
        if (guard.Blocked)
        {
            return new ExecutionResult(ExecutionStatus.Rejected, Error: $"Prohibited: {guard.Capability!.Name}.");
        }

        var def = catalogue.Find(env.Type);
        if (def is null)
        {
            return new ExecutionResult(ExecutionStatus.Rejected, Error: "Unknown command type.");
        }

        if (def.Level != env.Level)
        {
            return new ExecutionResult(ExecutionStatus.Rejected, Error: "The risk level does not match the catalogue.");
        }

        var paramErrors = CommandValidator.CheckParameters(def, env.Parameters).ToList();
        if (paramErrors.Count > 0)
        {
            return new ExecutionResult(ExecutionStatus.Rejected, Error: paramErrors[0]);
        }

        // Level 2 and 3 need the approvals in the envelope too: the agent does not rely on the gateway having checked.
        var needed = def.Level switch { RiskLevel.Level1 => 0, RiskLevel.Level2 => 1, _ => 2 };
        if (!env.EmergencyOverride && env.Approvers.Distinct(StringComparer.OrdinalIgnoreCase).Count(a => !string.Equals(a, env.RequestedBy, StringComparison.OrdinalIgnoreCase)) < needed)
        {
            return new ExecutionResult(ExecutionStatus.Rejected, Error: "The envelope carries too few approvals for this risk level.");
        }

        var handler = handlers.Find(env.Type);
        if (handler is null)
        {
            return new ExecutionResult(ExecutionStatus.Rejected, Error: "Not supported on this agent.");
        }

        lock (_gate)
        {
            if (!_seen.Add(env.CommandId))
            {
                return new ExecutionResult(ExecutionStatus.Rejected, Error: "This command was already received.");
            }
        }

        if (beforeRun is not null && !await beforeRun())
        {
            lock (_gate)
            {
                _seen.Remove(env.CommandId);
            }

            return new ExecutionResult(ExecutionStatus.Skipped, Error: "The server did not confirm the command.");
        }

        var attempts = def.SafeToRepeat ? Math.Max(1, maxRepeatAttempts) : 1;
        HandlerResult? last = null;
        for (var i = 0; i < attempts; i++)
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(def.Timeout);
            try
            {
                last = await handler.HandleAsync(new HandlerContext(env.CommandId, env.CorrelationId, env.TerminalId, env.Parameters), cts.Token);
                if (last.Success)
                {
                    return new ExecutionResult(ExecutionStatus.Completed, last.Summary);
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                last = new HandlerResult(false, Error: "The command timed out on the agent.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                last = new HandlerResult(false, Error: ex.GetType().Name + ": " + ex.Message);
            }
        }

        return new ExecutionResult(ExecutionStatus.Failed, last?.Summary, last?.Error ?? "The command failed.");
    }
}
