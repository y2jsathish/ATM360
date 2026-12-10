namespace Atm360.RemoteOperations;

public static class CommandStateMachine
{
    private static readonly Dictionary<CommandState, CommandState[]> Allowed = new()
    {
        [CommandState.Pending] = [CommandState.Accepted, CommandState.Canceled, CommandState.TimedOut, CommandState.Failed],
        [CommandState.Accepted] = [CommandState.Executing, CommandState.Canceled, CommandState.TimedOut, CommandState.Failed],
        [CommandState.Executing] = [CommandState.Completed, CommandState.Failed, CommandState.TimedOut],
        [CommandState.Completed] = [],
        [CommandState.Failed] = [],
        [CommandState.Canceled] = [],
        [CommandState.TimedOut] = [],
    };

    public static bool IsTerminal(CommandState s) => s is CommandState.Completed or CommandState.Failed or CommandState.Canceled or CommandState.TimedOut;

    public static bool CanMove(CommandState from, CommandState to) => Allowed[from].Contains(to);

    public static IReadOnlyList<CommandState> Open { get; } = [CommandState.Pending, CommandState.Accepted, CommandState.Executing];
}
