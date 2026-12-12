using System.Text;
using MySsh.Infrastructure;
using Terminal.Gui;

namespace MySsh.App;

/// <summary>
/// Shows ssh questions as dialogs on top of the running Terminal.Gui screen, so
/// the file manager keeps running while a transfer authenticates.
/// </summary>
internal sealed class TuiAskpassPresenter : IAskpassPresenter
{
    private readonly HashSet<string> _shownLoginUrls = new(StringComparer.Ordinal);
    private Dialog? _active;

    /// <summary>Receives ssh output for the status line while a file manager window is open.</summary>
    internal static Action<string>? StatusLine { get; set; }

    public Task<string?> AskAsync(AskpassPrompt prompt, CancellationToken cancellationToken)
    {
        var loop = Application.MainLoop ?? throw new OperationCanceledException("The terminal UI is not running.");
        var completion = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var registration = cancellationToken.Register(() =>
        {
            completion.TrySetCanceled(cancellationToken);
            loop.Invoke(() => { if (_active is { } dialog) Application.RequestStop(dialog); });
        });
        loop.Invoke(() =>
        {
            if (completion.Task.IsCompleted) return;
            try { completion.TrySetResult(Show(prompt)); }
            catch (Exception ex) { completion.TrySetException(ex); }
        });
        return WaitAsync();

        async Task<string?> WaitAsync()
        {
            using (registration) return await completion.Task.ConfigureAwait(false);
        }
    }

    public void ShowOutput(string line)
    {
        var loop = Application.MainLoop;
        if (loop is null) return;
        loop.Invoke(() =>
        {
            if (CloudflareAccessNotice.TryGetLoginUrl(line, out var url))
            {
                StatusLine?.Invoke("Cloudflare Access login required: " + url);
                if (_shownLoginUrls.Add(url)) ShowLoginUrl(url);
                return;
            }
            if (!string.IsNullOrWhiteSpace(line)) StatusLine?.Invoke("ssh: " + line.Trim());
        });
    }

    private string? Show(AskpassPrompt prompt)
    {
        string? answer = null;
        var width = Math.Max(20, Math.Min(78, Application.Driver.Cols - 2));
        var lines = Wrap(prompt.Text.TrimEnd(), width - 4);
        var height = Math.Max(7, Math.Min(Application.Driver.Rows - 2, lines.Count + (prompt.IsYesNo ? 5 : 7)));
        var title = prompt.Kind switch
        {
            AskpassPromptKind.Passphrase => "SSH key passphrase",
            AskpassPromptKind.Password => "SSH password",
            AskpassPromptKind.HostKey => "SSH host key",
            AskpassPromptKind.Confirm => "SSH confirmation",
            _ => "SSH authentication"
        };
        Dialog dialog;
        if (prompt.IsYesNo)
        {
            var yes = new Button("Yes");
            var no = new Button("No") { IsDefault = true };
            dialog = new Dialog(title, width, height, yes, no);
            yes.Clicked += () => { answer = "yes"; Application.RequestStop(dialog); };
            no.Clicked += () => { answer = "no"; Application.RequestStop(dialog); };
            dialog.Add(new Label(string.Join("\n", lines)) { X = 1, Y = 1, Width = Dim.Fill(1), Height = lines.Count });
        }
        else
        {
            var ok = new Button("OK") { IsDefault = true };
            var cancel = new Button("Cancel");
            dialog = new Dialog(title, width, height, ok, cancel);
            var field = new TextField("") { X = 1, Y = lines.Count + 2, Width = Dim.Fill(1), Height = 1, Secret = true };
            ok.Clicked += () => { answer = field.Text?.ToString() ?? ""; Application.RequestStop(dialog); };
            cancel.Clicked += () => Application.RequestStop(dialog);
            dialog.Add(new Label(string.Join("\n", lines)) { X = 1, Y = 1, Width = Dim.Fill(1), Height = lines.Count }, field);
            field.SetFocus();
        }
        _active = dialog;
        try { Application.Run(dialog); }
        finally
        {
            _active = null;
            dialog.Dispose();
        }
        return answer;
    }

    private static void ShowLoginUrl(string url)
    {
        var width = Math.Max(20, Math.Min(90, Application.Driver.Cols - 2));
        var ok = new Button("OK") { IsDefault = true };
        using var dialog = new Dialog("Cloudflare Access login", width, 9, ok);
        dialog.Add(new Label("cloudflared opened your browser to log in. If it did not open, visit:") { X = 1, Y = 1, Width = Dim.Fill(1) },
            new TextField(url) { X = 1, Y = 3, Width = Dim.Fill(1), ReadOnly = true });
        ok.Clicked += () => Application.RequestStop(dialog);
        Application.Run(dialog);
    }

    internal static List<string> Wrap(string text, int width)
    {
        width = Math.Max(10, width);
        var result = new List<string>();
        foreach (var raw in text.Replace("\r\n", "\n").Split('\n'))
        {
            var line = raw;
            while (line.Length > width)
            {
                var cut = line.LastIndexOf(' ', width);
                if (cut <= 0) cut = width;
                result.Add(line[..cut]);
                line = line[cut..].TrimStart();
            }
            result.Add(line);
        }
        return result;
    }
}

/// <summary>
/// Reads ssh questions on the authentication screen (before the file manager
/// starts, or during a reconnect). my-ssh reads the keys; ssh never owns the terminal.
/// </summary>
internal sealed class ConsoleAskpassPresenter : IAskpassPresenter
{
    private readonly object _output = new();
    private volatile bool _interrupted;

    internal static IDisposable Attach(AskpassBroker broker)
    {
        var presenter = new ConsoleAskpassPresenter();
        ConsoleCancelEventHandler cancel = (_, args) => { args.Cancel = true; presenter._interrupted = true; };
        Console.CancelKeyPress += cancel;
        try
        {
            var attached = broker.Attach(presenter);
            return new Release(() =>
            {
                attached.Dispose();
                Console.CancelKeyPress -= cancel;
            });
        }
        catch
        {
            Console.CancelKeyPress -= cancel;
            throw;
        }
    }

    public void ShowOutput(string line)
    {
        lock (_output) Console.Error.WriteLine(line);
    }

    public Task<string?> AskAsync(AskpassPrompt prompt, CancellationToken cancellationToken) =>
        Task.Run(() => Read(prompt, cancellationToken), cancellationToken);

    private string? Read(AskpassPrompt prompt, CancellationToken ct)
    {
        _interrupted = false;
        var echo = prompt.IsYesNo;
        lock (_output)
        {
            var text = prompt.Text;
            Console.Error.Write(text.EndsWith(' ') ? text : text + " ");
            if (prompt.IsYesNo && !text.Contains("(yes/no", StringComparison.Ordinal)) Console.Error.Write("(yes/no) ");
        }
        var buffer = new StringBuilder();
        while (true)
        {
            if (ct.IsCancellationRequested) { NewLine(); ct.ThrowIfCancellationRequested(); }
            if (_interrupted) { NewLine(); return null; }
            if (!Console.KeyAvailable) { Thread.Sleep(20); continue; }
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                NewLine();
                return buffer.ToString();
            }
            if (key.Key == ConsoleKey.Escape || (key.Key == ConsoleKey.C && key.Modifiers.HasFlag(ConsoleModifiers.Control)))
            {
                NewLine();
                return null;
            }
            if (key.Key == ConsoleKey.Backspace)
            {
                if (buffer.Length == 0) continue;
                buffer.Length--;
                if (echo) lock (_output) Console.Error.Write("\b \b");
                continue;
            }
            if (char.IsControl(key.KeyChar)) continue;
            buffer.Append(key.KeyChar);
            if (echo) lock (_output) Console.Error.Write(key.KeyChar);
        }

        void NewLine()
        {
            lock (_output) Console.Error.WriteLine();
        }
    }

    private sealed class Release(Action release) : IDisposable
    {
        private Action? _release = release;
        public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
    }
}
