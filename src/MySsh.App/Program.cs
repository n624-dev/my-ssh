using MySsh.Core;
using MySsh.Infrastructure;
using System.Text;
using Terminal.Gui;

namespace MySsh.App;

internal static class Program
{
    private static Encoding? _previousOutputEncoding;
    private static IDisposable? _tuiAskpass;

    public static async Task<int> Main(string[] args)
    {
        // OpenSSH started this executable as SSH_ASKPASS: answer and exit
        // without touching the terminal (docs/ssh-authentication.md).
        if (AskpassClient.IsRequested) return await AskpassClient.RunAsync(args);

        AskpassBroker? askpass = null;
        try
        {
            string? settingsDirectory = null;
            if (args.Length == 1 && args[0] is "--help" or "-h")
            {
                Console.WriteLine("Usage: my-ssh [--config-dir <directory>]");
                return 0;
            }
            if (args.Length == 2 && args[0] == "--config-dir" && !string.IsNullOrWhiteSpace(args[1]))
                settingsDirectory = Path.GetFullPath(args[1]);
            else if (args.Length != 0)
                throw new ArgumentException("Usage: my-ssh [--config-dir <directory>]");

            var version = await OpenSsh.GetVersionAsync(CancellationToken.None);
            askpass = StartAskpass(version);
            OpenSsh.Askpass = askpass;
            using var settings = new SettingsStore(settingsDirectory);

            while (true)
            {
                SelectionResult? selection;
                InitializeUi();
                try
                {
                    selection = SelectionUi.Run(settings);
                }
                finally
                {
                    ShutdownUi();
                }

                if (selection is null || selection.Action == RequestedAction.Exit)
                    return 0;

                if (selection.Action == RequestedAction.OpenSsh)
                {
                    await OpenSsh.RunInteractiveAsync(selection.Connection, CancellationToken.None);
                    continue;
                }

                await FileManagerSession.RunAsync(selection.Connection, settings);
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("my-ssh failed: " + ex.Message);
            return 1;
        }
        finally
        {
            OpenSsh.Askpass = null;
            if (askpass is not null) await askpass.DisposeAsync();
        }
    }

    // Askpass mode needs SSH_ASKPASS_REQUIRE (OpenSSH 8.4+). Otherwise, or if
    // MYSSH_TERMINAL_AUTH=1, ssh keeps reading the terminal as before.
    internal static AskpassBroker? StartAskpass(Version? version)
    {
        if (Environment.GetEnvironmentVariable("MYSSH_TERMINAL_AUTH") == "1") return null;
        if (version is null || version < OpenSsh.AskpassRequireVersion) return null;
        try { return AskpassBroker.Start(); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return null;
        }
    }

    internal static void InitializeUi()
    {
        // WindowsDriver writes a NUL continuation cell after each wide rune.
        // Windows Terminal displays that as extra space, shifting the rest of
        // the row (including the pane borders). NetDriver emits Unicode via VT.
        Application.UseSystemConsole = OperatingSystem.IsWindows();
        if (OperatingSystem.IsWindows())
        {
            _previousOutputEncoding = Console.OutputEncoding;
            Console.OutputEncoding = new UTF8Encoding(false);
        }
        try { Application.Init(); }
        catch
        {
            RestoreOutputEncoding();
            throw;
        }
        _tuiAskpass = OpenSsh.Askpass?.Attach(new TuiAskpassPresenter());
    }

    internal static void ShutdownUi()
    {
        Interlocked.Exchange(ref _tuiAskpass, null)?.Dispose();
        try { Application.Shutdown(); }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(null);
            RestoreOutputEncoding();
        }
    }

    private static void RestoreOutputEncoding()
    {
        if (_previousOutputEncoding is not { } previous) return;
        _previousOutputEncoding = null;
        Console.OutputEncoding = previous;
    }
}
