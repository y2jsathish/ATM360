using Atm360.RemoteOperations;

namespace Atm360.ServiceManagement;

public sealed class ServicesListHandler(ServiceManager manager) : ICommandHandler
{
    public string CommandType => "services.list";

    public async Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct)
    {
        var rows = await manager.ListAsync(ct);
        return new HandlerResult(true, Text.Render(rows.Select(r => $"{r.Logical}={(r.Real is null ? "not mapped" : r.State.ToString())}")));
    }
}

public sealed class ServicesConfigCollectHandler(ServiceManager manager) : ICommandHandler
{
    public string CommandType => "services.config.collect";

    public Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct)
    {
        var logical = context.Parameters.GetValueOrDefault("service", string.Empty);
        if (manager.Resolve(logical) is null)
        {
            return Task.FromResult(new HandlerResult(false, Error: $"'{logical}' is not mapped to a Windows service on this ATM."));
        }

        var c = manager.Config(logical);
        return Task.FromResult(c is null
            ? new HandlerResult(false, Error: $"No configuration found for '{logical}'.")
            : new HandlerResult(true, $"{logical}: exe={c.Executable}; account={c.Account}; start={c.StartType}; depends=[{string.Join(',', c.DependsOn)}]"));
    }
}

public sealed class ServicesRestartHandler(ServiceManager manager) : ICommandHandler
{
    public string CommandType => "services.restart";

    public async Task<HandlerResult> HandleAsync(HandlerContext context, CancellationToken ct)
    {
        var r = await manager.RestartAsync(context.Parameters.GetValueOrDefault("service", string.Empty), ct);
        return r.Success ? new HandlerResult(true, r.Summary) : new HandlerResult(false, Error: r.Summary);
    }
}

public static class ServiceHandlers
{
    public static IReadOnlyList<ICommandHandler> Create(ServiceManager manager) =>
        [new ServicesListHandler(manager), new ServicesConfigCollectHandler(manager), new ServicesRestartHandler(manager)];
}
