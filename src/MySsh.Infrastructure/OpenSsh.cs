using System.Diagnostics;
using System.Text.RegularExpressions;
using MySsh.Core;

namespace MySsh.Infrastructure;

public static partial class OpenSsh
{
    /// <summary>OpenSSH 8.4 added SSH_ASKPASS_REQUIRE, which askpass mode depends on.</summary>
    public static readonly Version AskpassRequireVersion = new(8, 4);

    private static AskpassBroker? _askpass;

    /// <summary>
    /// When set, ssh processes for SFTP and checksums run without the my-ssh
    /// console and ask questions through this broker. Null keeps the terminal
    /// hand-off. See docs/ssh-authentication.md.
    /// </summary>
    public static AskpassBroker? Askpass
    {
        get => Volatile.Read(ref _askpass);
        set => Volatile.Write(ref _askpass, value);
    }

    public static Process StartSftpSubsystem(Connection connection)
    {
        connection.Validate();
        var broker = Askpass;
        var info = new ProcessStartInfo("ssh")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = broker is not null,
            CreateNoWindow = broker is not null
        };
        info.ArgumentList.Add("-T");
        info.ArgumentList.Add("-s");
        info.ArgumentList.Add("-l");
        info.ArgumentList.Add(connection.User);
        info.ArgumentList.Add(connection.Host);
        info.ArgumentList.Add("sftp");
        if (broker is null)
            return Process.Start(info) ?? throw new IOException("Could not start OpenSSH ssh client.");

        var registration = broker.Register(interactive: true);
        try
        {
            registration.Apply(info);
            var process = Process.Start(info) ?? throw new IOException("Could not start OpenSSH ssh client.");
            _ = ForwardErrorsAsync(process, broker, registration);
            return process;
        }
        catch
        {
            registration.Dispose();
            throw;
        }
    }

    // Always drain standard error so a full pipe can never block ssh. The
    // registration lives exactly as long as the ssh process can ask questions.
    private static async Task ForwardErrorsAsync(Process process, AskpassBroker broker, AskpassRegistration registration)
    {
        try
        {
            while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
                broker.ReportOutput(line);
            await process.WaitForExitAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        finally { registration.Dispose(); }
    }

    public static async Task<int> RunInteractiveAsync(Connection connection, CancellationToken cancellationToken)
    {
        connection.Validate();
        var info = new ProcessStartInfo("ssh")
        {
            UseShellExecute = false,
            RedirectStandardInput = false,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };
        info.ArgumentList.Add("-l");
        info.ArgumentList.Add(connection.User);
        info.ArgumentList.Add(connection.Host);

        using var process = Process.Start(info) ?? throw new IOException("Could not start OpenSSH ssh client.");
        await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        return process.ExitCode;
    }

    public static async Task EnsureAvailableAsync(CancellationToken cancellationToken) =>
        _ = await GetVersionAsync(cancellationToken).ConfigureAwait(false);

    /// <summary>Returns the OpenSSH version, or null if `ssh -V` does not report one.</summary>
    public static async Task<Version?> GetVersionAsync(CancellationToken cancellationToken)
    {
        var info = new ProcessStartInfo("ssh")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.ArgumentList.Add("-V");
        Process process;
        try { process = Process.Start(info) ?? throw new IOException("OpenSSH ssh was not found in PATH."); }
        catch (System.ComponentModel.Win32Exception ex) { throw new IOException("OpenSSH ssh is required and must be available in PATH.", ex); }
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            var errors = process.StandardError.ReadToEndAsync(cancellationToken);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            if (process.ExitCode != 0)
                throw new IOException("OpenSSH ssh is required and must be available in PATH.");
            return ParseVersion(await errors.ConfigureAwait(false) + "\n" + await output.ConfigureAwait(false));
        }
    }

    public static Version? ParseVersion(string text)
    {
        var match = VersionPattern().Match(text ?? "");
        if (!match.Success) return null;
        return new Version(int.Parse(match.Groups["major"].Value), int.Parse(match.Groups["minor"].Value));
    }

    [GeneratedRegex(@"OpenSSH_(?:for_Windows_)?(?<major>\d{1,3})\.(?<minor>\d{1,3})", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}
