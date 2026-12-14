using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serilog;

namespace Atm360.Agent;

/// <summary>The agent's entry point, kept in the library so it can be tested. The executable's Main only calls this.</summary>
public static class AgentProgram
{
    public static async Task<int> RunAsync(string[] args, TextWriter? output = null, Action<Microsoft.Extensions.DependencyInjection.IServiceCollection>? preRegister = null, CancellationToken stop = default)
    {
        output ??= Console.Out;
        var command = AgentCommandLine.Parse(args, out var usageError);
        if (usageError is not null)
        {
            await output.WriteLineAsync(usageError).ConfigureAwait(false);
            await output.WriteLineAsync(AgentCommandLine.HelpText).ConfigureAwait(false);
            return AgentExitCodes.Usage;
        }

        switch (command)
        {
            case AgentCommand.Help:
                await output.WriteLineAsync(AgentCommandLine.HelpText).ConfigureAwait(false);
                return AgentExitCodes.Success;
            case AgentCommand.Version:
                await output.WriteLineAsync(new AgentRuntimeInfo(TimeProvider.System).Version).ConfigureAwait(false);
                return AgentExitCodes.Success;
        }

        IConfigurationRoot configuration;
        AgentOptions agent;
        try
        {
            var explicitFile = AgentComposition.ConfigFileFromArgs(args);
            if (explicitFile is not null && !File.Exists(explicitFile))
            {
                await output.WriteLineAsync("Configuration could not be read: --config-file '" + explicitFile + "' does not exist.").ConfigureAwait(false);
                return AgentExitCodes.Configuration;
            }

            configuration = AgentComposition.BuildConfiguration(args);
            agent = AgentComposition.BindAgent(configuration);
        }
        catch (Exception ex) when (ex is InvalidOperationException or FormatException or IOException or InvalidDataException)
        {
            // a site file that is not valid JSON surfaces as InvalidDataException; it must end as a configuration error (78), not as an unhandled crash
            await output.WriteLineAsync("Configuration could not be read: " + ex.Message).ConfigureAwait(false);
            return AgentExitCodes.Configuration;
        }

        if (command == AgentCommand.DiscoverDevices)
        {
            await output.WriteLineAsync(DeviceDiscoveryReport.Run(configuration)).ConfigureAwait(false);
            return AgentExitCodes.Success;
        }

        var errors = ConfigurationValidator.Validate(configuration);
        if (command == AgentCommand.ValidateConfig)
        {
            if (errors.Count == 0)
            {
                await output.WriteLineAsync("Configuration is valid.").ConfigureAwait(false);
                return AgentExitCodes.Success;
            }

            foreach (var e in errors)
            {
                await output.WriteLineAsync("  - " + e).ConfigureAwait(false);
            }

            return AgentExitCodes.Configuration;
        }

        var useEventLog = !Environment.UserInteractive;
        var bootstrap = TryBootstrap(agent, useEventLog);
        try
        {
            if (errors.Count > 0)
            {
                foreach (var e in errors)
                {
                    bootstrap?.Fatal("Invalid configuration: {Problem}", e);
                    await output.WriteLineAsync("Invalid configuration: " + e).ConfigureAwait(false);
                }

                return AgentExitCodes.Configuration;
            }

            using var host = AgentComposition.Build(args, preRegister, configuration, useEventLog);
            FatalErrorHandler.Install(host.Services.GetService(typeof(ILoggerFactory)) is ILoggerFactory f ? f.CreateLogger("Atm360.Agent.Fatal") : null);
            await host.RunAsync(stop).ConfigureAwait(false);
            return AgentExitCodes.Success;
        }
        catch (Exception ex)
        {
            bootstrap?.Fatal(ex, "The agent stopped because of an unhandled error.");
            await output.WriteLineAsync("The agent stopped because of an unhandled error: " + ex.Message).ConfigureAwait(false);
            return AgentExitCodes.RuntimeFailure;
        }
        finally
        {
            bootstrap?.Dispose();
        }
    }

    private static Serilog.Core.Logger? TryBootstrap(AgentOptions agent, bool useEventLog)
    {
        try
        {
            return (Serilog.Core.Logger)AgentLogging.CreateBootstrap(agent, useEventLog);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // cannot even log to file: the exit code and the console output are all that is left
        }
    }
}

/// <summary>
/// Last-resort handlers. An unhandled exception on any thread ends the process, after it has been logged and the log flushed, so the service
/// control manager's recovery actions restart a clean process instead of leaving a damaged one running. Unobserved task exceptions are logged
/// but do not end the process: they usually come from a fire-and-forget continuation that has already done its job.
/// </summary>
public static class FatalErrorHandler
{
    private static int _installed;

    public static void Install(Microsoft.Extensions.Logging.ILogger? logger)
    {
        if (logger is null || Interlocked.Exchange(ref _installed, 1) != 0)
        {
            return;
        }

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Report(logger, e.ExceptionObject as Exception, e.IsTerminating);
            Log.CloseAndFlush();
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            logger.LogError(e.Exception, "An unobserved task exception occurred.");
            e.SetObserved();
        };
    }

    internal static void Report(Microsoft.Extensions.Logging.ILogger logger, Exception? ex, bool terminating) =>
        logger.LogCritical(ex, "Unhandled exception. The process {Outcome}.", terminating ? "is terminating and will be restarted by the service control manager" : "continues");
}
