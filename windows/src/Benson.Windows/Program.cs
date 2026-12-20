using Benson.Core.Audio;
using Benson.Core.MCP;
using Benson.Core.State;
using Benson.Windows.Hands;
using Benson.Windows.Security;
using Benson.Windows.UI;
using Wpf = System.Windows;

namespace Benson.Windows;

public static class Program
{
    private const uint AttachParentProcess = 0xFFFFFFFFu;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--voice-regression", StringComparer.Ordinal))
        {
            if (!Console.IsOutputRedirected)
            {
                _ = WpfHelpers.AttachConsole(AttachParentProcess);
            }
            return VoiceRegressionHarness.RunCommandLine(args);
        }

        if (args.Contains("--mcp", StringComparer.Ordinal))
        {
            return RunMcpServer();
        }

        if (!TryAcquireSingleInstanceMutex(out var mutex))
        {
            return 0;
        }

        using (mutex)
        {
            var app = new Wpf.Application
            {
                ShutdownMode = Wpf.ShutdownMode.OnExplicitShutdown
            };

            BensonApplication? host = null;
            try
            {
                host = new BensonApplication(app);
                app.Exit += (_, _) => host?.Dispose();
                host.Start();
                return app.Run();
            }
            finally
            {
                host?.Dispose();
            }
        }
    }

    private static int RunMcpServer()
    {
        if (!Console.IsInputRedirected && !Console.IsOutputRedirected)
        {
            _ = WpfHelpers.AttachConsole(AttachParentProcess);
        }

        using var cts = new CancellationTokenSource();
        ConsoleCancelEventHandler cancelHandler = (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
        EventHandler exitHandler = (_, _) => cts.Cancel();
        Console.CancelKeyPress += cancelHandler;
        AppDomain.CurrentDomain.ProcessExit += exitHandler;

        var metrics = new PopoverMetricsState();
        var secrets = new WindowsCredentialStore();
        var ax = new WindowsAccessibilityEngine(metrics);
        using var input = new WindowsInputInjector();
        using var vision = new WindowsScreenVisionEngine();
        using var tools = new WindowsSystemToolsEngine(ax, input);
        var server = new JarvisMcpServer(ax, input, vision, tools, secrets);

        try
        {
            using var stdin = Console.OpenStandardInput();
            using var stdout = Console.OpenStandardOutput();
            server.RunStdioAsync(stdin, stdout, cts.Token).GetAwaiter().GetResult();
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        finally
        {
            Console.CancelKeyPress -= cancelHandler;
            AppDomain.CurrentDomain.ProcessExit -= exitHandler;
        }
    }

    private static bool TryAcquireSingleInstanceMutex(out Mutex? mutex)
    {
        // Use session-local mutex so another user on a shared Windows machine cannot block launch.
        try
        {
            mutex = new Mutex(initiallyOwned: true, BensonApplication.FallbackSingleInstanceMutexName, out bool createdNew);
            if (!createdNew)
            {
                mutex.Dispose();
                mutex = null;
                return false;
            }
            return true;
        }
        catch
        {
            mutex = null;
            return true;
        }
    }
}
