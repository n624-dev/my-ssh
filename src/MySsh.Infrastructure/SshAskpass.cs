using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace MySsh.Infrastructure;

public enum AskpassPromptKind { Passphrase, Password, HostKey, Confirm, Notification, Other }

/// <summary>A question OpenSSH asked through SSH_ASKPASS. See docs/ssh-authentication.md.</summary>
public sealed partial record AskpassPrompt(AskpassPromptKind Kind, string Text, string? KeyPath)
{
    public bool IsYesNo => Kind is AskpassPromptKind.HostKey or AskpassPromptKind.Confirm;

    public static AskpassPrompt Classify(string text, string? hint)
    {
        text ??= "";
        if (string.Equals(hint, "none", StringComparison.Ordinal))
            return new(AskpassPromptKind.Notification, text, null);
        if (string.Equals(hint, "confirm", StringComparison.Ordinal))
            return new(AskpassPromptKind.Confirm, text, null);
        var passphrase = PassphrasePattern().Match(text);
        if (passphrase.Success)
            return new(AskpassPromptKind.Passphrase, text, passphrase.Groups["path"].Value);
        if (text.Contains("(yes/no", StringComparison.Ordinal))
            return new(AskpassPromptKind.HostKey, text, null);
        if (text.TrimEnd().EndsWith("password:", StringComparison.OrdinalIgnoreCase))
            return new(AskpassPromptKind.Password, text, null);
        return new(AskpassPromptKind.Other, text, null);
    }

    [GeneratedRegex(@"\AEnter passphrase for key '(?<path>[^\r\n]+)':\s*\z", RegexOptions.CultureInvariant)]
    private static partial Regex PassphrasePattern();
}

/// <summary>Shows askpass questions and ssh output to the user. Implemented by the UI.</summary>
public interface IAskpassPresenter
{
    /// <summary>Returns the answer, or null if the user declined. Yes/no prompts return "yes" or "no".</summary>
    Task<string?> AskAsync(AskpassPrompt prompt, CancellationToken cancellationToken);

    /// <summary>A line printed by ssh or its ProxyCommand on standard error.</summary>
    void ShowOutput(string line);
}

/// <summary>Detects the Cloudflare Access login URL that cloudflared prints on standard error.</summary>
public static class CloudflareAccessNotice
{
    public static bool TryGetLoginUrl(string line, out string url)
    {
        url = "";
        var text = (line ?? "").Trim();
        if (!text.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || text.Contains(' ')) return false;
        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return false;
        if (!uri.AbsolutePath.StartsWith("/cdn-cgi/access/", StringComparison.Ordinal)) return false;
        url = text;
        return true;
    }
}

internal static class AskpassProtocol
{
    internal const int MaxStringBytes = 64 * 1024;
    internal const byte Answered = 1;
    internal const byte Declined = 0;

    internal static async Task WriteStringAsync(Stream stream, string value, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        if (bytes.Length > MaxStringBytes) throw new IOException("Askpass message is too long.");
        var header = BitConverter.GetBytes(bytes.Length);
        if (!BitConverter.IsLittleEndian) Array.Reverse(header);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    internal static async Task<string> ReadStringAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        if (!BitConverter.IsLittleEndian) Array.Reverse(header);
        var length = BitConverter.ToInt32(header);
        if (length is < 0 or > MaxStringBytes) throw new IOException("Invalid askpass message length.");
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }
}

/// <summary>
/// The my-ssh executable acting as SSH_ASKPASS. It forwards the question to the
/// running my-ssh instance and prints the answer. It never touches the terminal.
/// </summary>
public static class AskpassClient
{
    public static bool IsRequested =>
        Environment.GetEnvironmentVariable(AskpassBroker.EndpointVariable) is { Length: > 0 } &&
        Environment.GetEnvironmentVariable(AskpassBroker.TokenVariable) is { Length: > 0 };

    public static async Task<int> RunAsync(string[] args)
    {
        var endpoint = Environment.GetEnvironmentVariable(AskpassBroker.EndpointVariable) ?? "";
        var token = Environment.GetEnvironmentVariable(AskpassBroker.TokenVariable) ?? "";
        var hint = Environment.GetEnvironmentVariable("SSH_ASKPASS_PROMPT") ?? "";
        var prompt = string.Join(' ', args);
        try
        {
            await using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            using var connect = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await pipe.ConnectAsync(connect.Token).ConfigureAwait(false);
            await AskpassProtocol.WriteStringAsync(pipe, token, CancellationToken.None).ConfigureAwait(false);
            await AskpassProtocol.WriteStringAsync(pipe, hint, CancellationToken.None).ConfigureAwait(false);
            await AskpassProtocol.WriteStringAsync(pipe, prompt, CancellationToken.None).ConfigureAwait(false);
            await pipe.FlushAsync().ConfigureAwait(false);
            var status = new byte[1];
            await pipe.ReadExactlyAsync(status, CancellationToken.None).ConfigureAwait(false);
            if (status[0] != AskpassProtocol.Answered) return 1;
            var answer = await AskpassProtocol.ReadStringAsync(pipe, CancellationToken.None).ConfigureAwait(false);
            using var stdout = Console.OpenStandardOutput();
            var bytes = Encoding.UTF8.GetBytes(answer + "\n");
            await stdout.WriteAsync(bytes).ConfigureAwait(false);
            await stdout.FlushAsync().ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or TimeoutException)
        {
            return 1;
        }
    }
}

/// <summary>
/// Answers SSH_ASKPASS questions for every ssh process my-ssh starts.
/// Remembers key passphrases for this run only; never answers passwords or host
/// keys automatically. See docs/ssh-authentication.md.
/// </summary>
public sealed class AskpassBroker : IAsyncDisposable
{
    public const string EndpointVariable = "MYSSH_ASKPASS_ENDPOINT";
    public const string TokenVariable = "MYSSH_ASKPASS_TOKEN";
    private const int MaxBufferedOutput = 50;

    private readonly string _executable;
    private readonly ConcurrentDictionary<string, Registration> _registrations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _passphrases = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private readonly SemaphoreSlim _prompting = new(1, 1);
    private readonly Queue<string> _bufferedOutput = new();
    private readonly CancellationTokenSource _lifetime = new();
    private IAskpassPresenter? _presenter;
    private CancellationTokenSource _presenterLifetime = new();
    private TaskCompletionSource _presenterAttached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _listener = Task.CompletedTask;
    private int _waitingPrompts;

    public string Endpoint { get; }

    private AskpassBroker(string executable, string endpoint)
    {
        _executable = executable;
        Endpoint = endpoint;
    }

    /// <summary>Starts listening. The executable must treat <see cref="AskpassClient.IsRequested"/> as askpass mode.</summary>
    public static AskpassBroker Start(string? executable = null)
    {
        executable ??= Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the my-ssh executable path.");
        var broker = new AskpassBroker(executable, "my-ssh-askpass-" + RandomToken());
        broker._listener = broker.ListenAsync();
        return broker;
    }

    /// <summary>True while a question waits for a presenter or output was buffered without one.</summary>
    public bool HasPendingWork
    {
        get { lock (_sync) return _waitingPrompts > 0 || (_presenter is null && _bufferedOutput.Count > 0); }
    }

    /// <summary>Creates the environment for one ssh process. Dispose when that process has exited.</summary>
    public AskpassRegistration Register(bool interactive)
    {
        var token = RandomToken();
        var registration = new Registration(interactive);
        _registrations[token] = registration;
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["SSH_ASKPASS"] = _executable,
            ["SSH_ASKPASS_REQUIRE"] = "force",
            // Older clients only consult askpass when DISPLAY is set.
            ["DISPLAY"] = Environment.GetEnvironmentVariable("DISPLAY") is { Length: > 0 } display ? display : "my-ssh",
            [EndpointVariable] = Endpoint,
            [TokenVariable] = token
        };
        return new AskpassRegistration(environment, () => _registrations.TryRemove(token, out _));
    }

    public IDisposable Attach(IAskpassPresenter presenter)
    {
        ArgumentNullException.ThrowIfNull(presenter);
        string[] buffered;
        CancellationTokenSource lifetime;
        lock (_sync)
        {
            if (_presenter is not null) throw new InvalidOperationException("An askpass presenter is already attached.");
            _presenter = presenter;
            lifetime = _presenterLifetime = new CancellationTokenSource();
            buffered = [.. _bufferedOutput];
            _bufferedOutput.Clear();
            _presenterAttached.TrySetResult();
        }
        foreach (var line in buffered) SafeShowOutput(presenter, line);
        return new Detacher(() =>
        {
            lock (_sync)
            {
                if (!ReferenceEquals(_presenter, presenter)) return;
                _presenter = null;
                _presenterAttached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            lifetime.Cancel();
        });
    }

    public void ReportOutput(string line)
    {
        IAskpassPresenter? presenter;
        lock (_sync)
        {
            presenter = _presenter;
            if (presenter is null)
            {
                _bufferedOutput.Enqueue(line);
                while (_bufferedOutput.Count > MaxBufferedOutput) _bufferedOutput.Dequeue();
            }
        }
        if (presenter is not null) SafeShowOutput(presenter, line);
    }

    /// <summary>Answers one question. Returns null to decline.</summary>
    internal async Task<string?> AnswerAsync(string token, string hint, string text, CancellationToken ct)
    {
        if (!_registrations.TryGetValue(token, out var registration)) return null;
        var prompt = AskpassPrompt.Classify(text, hint);
        if (prompt.Kind == AskpassPromptKind.Notification)
        {
            ReportOutput(prompt.Text);
            return "";
        }

        if (prompt.Kind == AskpassPromptKind.Passphrase && TryAnswerFromMemory(registration, prompt.KeyPath!, out var remembered))
            return remembered;
        if (!registration.Interactive) return null;

        await _prompting.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // Another ssh process may have been answered while this one waited.
            if (prompt.Kind == AskpassPromptKind.Passphrase && TryAnswerFromMemory(registration, prompt.KeyPath!, out remembered))
                return remembered;
            var answer = await AskPresenterAsync(prompt, ct).ConfigureAwait(false);
            if (answer is not null && prompt.Kind == AskpassPromptKind.Passphrase)
            {
                lock (_sync)
                {
                    _passphrases[prompt.KeyPath!] = answer;
                    registration.AnsweredKeys.Add(prompt.KeyPath!);
                }
            }
            return answer;
        }
        finally { _prompting.Release(); }
    }

    private bool TryAnswerFromMemory(Registration registration, string keyPath, out string answer)
    {
        lock (_sync)
        {
            // OpenSSH asks the same process again only after a wrong passphrase.
            // Forget the value and let the user answer; never retry it automatically.
            if (registration.AnsweredKeys.Contains(keyPath))
            {
                _passphrases.Remove(keyPath);
                answer = "";
                return false;
            }
            if (_passphrases.TryGetValue(keyPath, out var value))
            {
                registration.AnsweredKeys.Add(keyPath);
                answer = value;
                return true;
            }
        }
        answer = "";
        return false;
    }

    private async Task<string?> AskPresenterAsync(AskpassPrompt prompt, CancellationToken ct)
    {
        lock (_sync) _waitingPrompts++;
        try
        {
            while (true)
            {
                Task attached;
                IAskpassPresenter? presenter;
                CancellationToken presenterLifetime;
                lock (_sync)
                {
                    presenter = _presenter;
                    attached = _presenterAttached.Task;
                    presenterLifetime = _presenterLifetime.Token;
                }
                if (presenter is null)
                {
                    await attached.WaitAsync(ct).ConfigureAwait(false);
                    continue;
                }
                lock (_sync) _waitingPrompts--;
                try
                {
                    using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, presenterLifetime);
                    return await presenter.AskAsync(prompt, linked.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && presenterLifetime.IsCancellationRequested)
                {
                    // The screen closed while asking. Ask again on the next screen.
                }
                finally { lock (_sync) _waitingPrompts++; }
            }
        }
        finally { lock (_sync) _waitingPrompts--; }
    }

    private async Task ListenAsync()
    {
        var ct = _lifetime.Token;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream server;
            try
            {
                server = new NamedPipeServerStream(Endpoint, PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            }
            catch (IOException) when (!ct.IsCancellationRequested)
            {
                await Task.Delay(50, ct).ConfigureAwait(false);
                continue;
            }
            try { await server.WaitForConnectionAsync(ct).ConfigureAwait(false); }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                if (ct.IsCancellationRequested) return;
                continue;
            }
            _ = ServeAsync(server, ct);
        }
    }

    private async Task ServeAsync(NamedPipeServerStream server, CancellationToken lifetime)
    {
        await using (server)
        {
            try
            {
                using var request = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
                request.CancelAfter(TimeSpan.FromSeconds(10));
                var token = await AskpassProtocol.ReadStringAsync(server, request.Token).ConfigureAwait(false);
                var hint = await AskpassProtocol.ReadStringAsync(server, request.Token).ConfigureAwait(false);
                var text = await AskpassProtocol.ReadStringAsync(server, request.Token).ConfigureAwait(false);
                request.CancelAfter(Timeout.Infinite);
                // The client sends nothing more; a completed read means ssh gave up.
                var gone = server.ReadAsync(new byte[1], request.Token).AsTask();
                _ = gone.ContinueWith(_ =>
                {
                    try { request.Cancel(); }
                    catch (ObjectDisposedException) { /* The request already finished. */ }
                }, CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
                string? answer;
                try { answer = await AnswerAsync(token, hint, text, request.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
                if (answer is null) server.WriteByte(AskpassProtocol.Declined);
                else
                {
                    server.WriteByte(AskpassProtocol.Answered);
                    await AskpassProtocol.WriteStringAsync(server, answer, lifetime).ConfigureAwait(false);
                }
                await server.FlushAsync(lifetime).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or EndOfStreamException)
            {
                // A client that disconnects or sends garbage gets no answer.
            }
        }
    }

    private static void SafeShowOutput(IAskpassPresenter presenter, string line)
    {
        try { presenter.ShowOutput(line); }
        catch { /* Output display must never break the connection. */ }
    }

    private static string RandomToken() => Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    public async ValueTask DisposeAsync()
    {
        if (_lifetime.IsCancellationRequested) return;
        _lifetime.Cancel();
        try { await _listener.ConfigureAwait(false); } catch { }
        lock (_sync) _passphrases.Clear();
    }

    private sealed class Registration(bool interactive)
    {
        public bool Interactive { get; } = interactive;
        public HashSet<string> AnsweredKeys { get; } = new(StringComparer.Ordinal);
    }

    private sealed class Detacher(Action detach) : IDisposable
    {
        private Action? _detach = detach;
        public void Dispose() => Interlocked.Exchange(ref _detach, null)?.Invoke();
    }
}

/// <summary>Environment for one ssh process; disposing forgets its token.</summary>
public sealed class AskpassRegistration(IReadOnlyDictionary<string, string> environment, Action release) : IDisposable
{
    private Action? _release = release;
    public IReadOnlyDictionary<string, string> Environment { get; } = environment;

    public void Apply(System.Diagnostics.ProcessStartInfo info)
    {
        foreach (var (name, value) in Environment) info.Environment[name] = value;
    }

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}
