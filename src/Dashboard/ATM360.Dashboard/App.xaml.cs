using System.IO;
using System.Net.Http;
using System.Windows;
using Atm360.Dashboard.Core.Api;
using Atm360.Dashboard.Core.Auth;
using Atm360.Dashboard.Core.Live;
using Atm360.Dashboard.Core.ViewModels;
using Atm360.Dashboard.Services;

namespace Atm360.Dashboard;

public partial class App : Application
{
    private ShellViewModel? _shell;
    private readonly CancellationTokenSource _cts = new();

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += (_, args) =>
        {
            // A bug in one page must not take the operator's whole console down.
            File.AppendAllText(LogPath, $"{DateTimeOffset.Now:o} {args.Exception}\n");
            MessageBox.Show("Something went wrong in the dashboard. The details were written to " + LogPath, "ATM360", MessageBoxButton.OK, MessageBoxImage.Warning);
            args.Handled = true;
        };

        var (settings, problems) = DashboardSettings.Load(AppContext.BaseDirectory);
        if (problems.Count > 0)
        {
            MessageBox.Show("The dashboard is not configured:\n\n" + string.Join("\n", problems), "ATM360", MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(2);
            return;
        }

        ITokenProvider tokens = settings.Auth.Mode.Equals("Token", StringComparison.OrdinalIgnoreCase)
            ? new StaticTokenProvider(Environment.GetEnvironmentVariable("ATM360_TOKEN"))
            : new MsalTokenProvider(settings.Auth);
        var http = new HttpClient { BaseAddress = settings.Dashboard.ApiBaseUrl, Timeout = TimeSpan.FromSeconds(settings.RequestTimeoutSeconds) };
        var api = new DashboardApiClient(http, tokens);
        var hub = DashboardLiveClient.Build(new Uri(settings.Dashboard.ApiBaseUrl, "hubs/dashboard"), () => tokens.GetTokenAsync(CancellationToken.None));
        var live = new DashboardLiveClient(hub);
        _shell = new ShellViewModel(api, live, tokens, new WpfDispatcher(Dispatcher), settings.Dashboard, TimeProvider.System);

        var window = new MainWindow { DataContext = _shell };
        MainWindow = window;
        window.Show();
        await _shell.StartAsync(_cts.Token);
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        _cts.Cancel();
        if (_shell is not null)
        {
            await _shell.DisposeAsync();
        }

        base.OnExit(e);
    }

    private static string LogPath => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ATM360", "dashboard-errors.log");

    static App()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
    }
}
