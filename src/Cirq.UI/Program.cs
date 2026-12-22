using System.Reflection;
using System.Runtime.InteropServices;
using Avalonia;
using Cirq.Mcp;
using Cirq.UI.Agents;
using Cirq.UI.Services;

namespace Cirq.UI;

internal static class Program
{
    /// <summary>"1.7.0", from the Version the build was given (a v* tag's, in CI).</summary>
    public static string Version =>
        typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "?";

    /// <summary>
    /// Starts the editor. With <c>--mcp</c> it opens no window at all: it serves the Model Context Protocol on stdio for
    /// an AI agent instead (see <see cref="McpCommandLine"/>), on a circuit of its own or, with <c>--attach</c>, on the
    /// circuit open in a running editor.
    /// </summary>
    [STAThread]
    public static int Main(string[] args)
    {
        // Linux: put CirqAvalonia in the app launcher, with its icon (or take it out).
        if (DesktopEntry.IsCommand(args))
            return DesktopCommand(args[0].ToLowerInvariant());

        // Lets a build check that a packed program starts (the macOS one is run on the Mac runner).
        if (args is ["--version" or "-v"])
        {
            if (OperatingSystem.IsWindows())
                AttachConsole(-1);
            Console.WriteLine($"CirqAvalonia {Version}");
            return 0;
        }

        if (McpCommandLine.Wanted(args))
        {
            // Ctrl+C or a stop signal ends the server cleanly (the network door closes its port and ends its sessions).
            using var stop = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
            using var term = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
            return McpCommandLine.RunAsync(args, () => new EditorLibrary(), Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.Error, stop.Token)
                .GetAwaiter().GetResult();
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<App>()
        .UsePlatformDetect()
        .WithInterFont()
        .LogToTrace();

    private static int DesktopCommand(string command)
    {
        // A GUI program: borrow the console it was started from.
        if (OperatingSystem.IsWindows())
            AttachConsole(-1);

        if (!OperatingSystem.IsLinux())
        {
            Console.Error.WriteLine($"{command} is for Linux desktops; on Windows and macOS the app has its icon already.");
            return 2;
        }

        var dataHome = DesktopEntry.DataHome(
            Environment.GetEnvironmentVariable("XDG_DATA_HOME"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));

        try
        {
            if (command == DesktopEntry.UninstallCommand)
            {
                var removed = DesktopEntry.Uninstall(dataHome);
                Console.WriteLine(removed.Count == 0
                    ? "There was no desktop entry to remove."
                    : "Removed " + string.Join(" and ", removed) + ".");
                return 0;
            }

            if (Environment.ProcessPath is not { } executable)
            {
                Console.Error.WriteLine("Can't tell where this program is, so there's nothing to point the entry at.");
                return 1;
            }

            using var png = typeof(Program).Assembly.GetManifestResourceStream("AppIcon.png")!;
            using var bytes = new MemoryStream();
            png.CopyTo(bytes);
            var written = DesktopEntry.Install(dataHome, executable, bytes.ToArray());
            Console.WriteLine(
                $"CirqAvalonia is in the app launcher now ({written[0]}), with its icon. If you move the program, run install-desktop again.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            var verb = command == DesktopEntry.UninstallCommand ? "remove" : "write";
            Console.Error.WriteLine($"Couldn't {verb} the desktop entry: {ex.Message}");
            return 1;
        }
    }

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(int processId);
}
