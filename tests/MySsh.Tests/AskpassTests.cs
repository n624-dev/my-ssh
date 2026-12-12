using System.Diagnostics;
using System.Text;
using MySsh.App;
using MySsh.Core;
using MySsh.Infrastructure;

// docs/ssh-authentication.md: prompts are answered by my-ssh, passphrases are
// remembered for one run only, and nothing else is ever answered automatically.

internal sealed class AskpassClassificationCase : IRegressionCase
{
    public string Name => "A01 askpass prompt classification";

    public Task RunAsync()
    {
        var passphrase = AskpassPrompt.Classify("Enter passphrase for key 'C:\\Users\\me/.ssh/id_ed25519': ", null);
        RegressionCases.Check(passphrase.Kind == AskpassPromptKind.Passphrase && passphrase.KeyPath == "C:\\Users\\me/.ssh/id_ed25519",
            "Windows passphrase prompt was not recognised.");
        var unix = AskpassPrompt.Classify("Enter passphrase for key '/home/me/.ssh/id_rsa': ", "");
        RegressionCases.Check(unix.Kind == AskpassPromptKind.Passphrase && unix.KeyPath == "/home/me/.ssh/id_rsa",
            "Unix passphrase prompt was not recognised.");
        RegressionCases.Check(AskpassPrompt.Classify("me@example.test's password: ", null).Kind == AskpassPromptKind.Password,
            "Password prompt was not recognised.");
        var hostKey = AskpassPrompt.Classify("The authenticity of host 'example.test' can't be established.\n" +
            "ED25519 key fingerprint is SHA256:abc.\nAre you sure you want to continue connecting (yes/no/[fingerprint])? ", null);
        RegressionCases.Check(hostKey.Kind == AskpassPromptKind.HostKey && hostKey.IsYesNo, "Host key prompt was not recognised.");
        RegressionCases.Check(AskpassPrompt.Classify("Confirm user presence for key ED25519-SK", "none").Kind == AskpassPromptKind.Notification,
            "Notification hint was ignored.");
        RegressionCases.Check(AskpassPrompt.Classify("Allow use of key?", "confirm").Kind == AskpassPromptKind.Confirm,
            "Confirm hint was ignored.");
        RegressionCases.Check(AskpassPrompt.Classify("Verification code: ", null).Kind == AskpassPromptKind.Other,
            "Keyboard-interactive prompt was misclassified.");
        // A passphrase prompt must match exactly; anything else is never answered from memory.
        RegressionCases.Check(AskpassPrompt.Classify("Enter passphrase for key 'a': extra", null).Kind == AskpassPromptKind.Other,
            "A modified passphrase prompt was treated as a known key.");
        return Task.CompletedTask;
    }
}

internal sealed class AskpassVersionCase : IRegressionCase
{
    public string Name => "A02 OpenSSH version decides between askpass and terminal hand-off";

    public Task RunAsync()
    {
        RegressionCases.Check(OpenSsh.ParseVersion("OpenSSH_for_Windows_9.5p2, LibreSSL 3.8.2") == new Version(9, 5), "Windows OpenSSH version.");
        RegressionCases.Check(OpenSsh.ParseVersion("OpenSSH_10.6p1, OpenSSL 3.5.9 29 Sep 2026") == new Version(10, 6), "Portable OpenSSH version.");
        RegressionCases.Check(OpenSsh.ParseVersion("OpenSSH_8.1p1, OpenSSL 1.1.1") == new Version(8, 1), "Old OpenSSH version.");
        RegressionCases.Check(OpenSsh.ParseVersion("Sun_SSH_1.1") is null, "Non-OpenSSH client produced a version.");
        RegressionCases.Check(MySsh.App.Program.StartAskpass(new Version(8, 1)) is null, "Askpass started on OpenSSH without SSH_ASKPASS_REQUIRE.");
        RegressionCases.Check(MySsh.App.Program.StartAskpass(null) is null, "Askpass started for an unknown ssh client.");
        return Task.CompletedTask;
    }
}

internal sealed class AskpassCloudflareNoticeCase : IRegressionCase
{
    public string Name => "A03 Cloudflare Access login URL detection";

    public Task RunAsync()
    {
        RegressionCases.Check(CloudflareAccessNotice.TryGetLoginUrl("  https://app.example.test/cdn-cgi/access/cli?token=abc&aud=x ", out var url)
            && url == "https://app.example.test/cdn-cgi/access/cli?token=abc&aud=x", "Login URL was not detected.");
        foreach (var line in new[]
        {
            "A browser window should have opened at the following URL:",
            "http://app.example.test/cdn-cgi/access/cli?token=abc",
            "https://app.example.test/other/path",
            "visit https://app.example.test/cdn-cgi/access/cli now",
            ""
        })
            RegressionCases.Check(!CloudflareAccessNotice.TryGetLoginUrl(line, out _), "Not a login URL: " + line);
        var wrapped = TuiAskpassPresenter.Wrap("one two three four five six", 10);
        RegressionCases.Check(wrapped.All(line => line.Length <= 10) && string.Join(" ", wrapped) == "one two three four five six",
            "Prompt wrapping lost text.");
        return Task.CompletedTask;
    }
}

internal sealed class AskpassMemoryRulesCase : IRegressionCase
{
    public string Name => "A04 askpass remembers passphrases only and never retries a wrong answer";

    public async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        const string key = "Enter passphrase for key '/k/id_ed25519': ";
        const string password = "me@example.test's password: ";
        await using var broker = AskpassBroker.Start(Environment.ProcessPath);
        var presenter = new ScriptedPresenter();
        using var attached = broker.Attach(presenter);

        string Token(AskpassRegistration registration) => registration.Environment[AskpassBroker.TokenVariable];

        using var first = broker.Register(interactive: true);
        presenter.Answers.Enqueue("right");
        RegressionCases.Check(await broker.AnswerAsync(Token(first), "", key, ct) == "right" && presenter.Asked.Count == 1,
            "First passphrase was not asked.");

        using var second = broker.Register(interactive: true);
        RegressionCases.Check(await broker.AnswerAsync(Token(second), "", key, ct) == "right" && presenter.Asked.Count == 1,
            "Remembered passphrase was not reused for another ssh process.");

        // The same process asking again means the answer was wrong: ask the user, do not retry.
        presenter.Answers.Enqueue("corrected");
        RegressionCases.Check(await broker.AnswerAsync(Token(second), "", key, ct) == "corrected" && presenter.Asked.Count == 2,
            "A rejected passphrase was retried automatically.");
        using var third = broker.Register(interactive: true);
        RegressionCases.Check(await broker.AnswerAsync(Token(third), "", key, ct) == "corrected" && presenter.Asked.Count == 2,
            "Corrected passphrase was not remembered.");

        presenter.Answers.Enqueue("pw1");
        presenter.Answers.Enqueue("pw2");
        RegressionCases.Check(await broker.AnswerAsync(Token(first), "", password, ct) == "pw1", "Password was not asked.");
        RegressionCases.Check(await broker.AnswerAsync(Token(third), "", password, ct) == "pw2" && presenter.Asked.Count == 4,
            "A password was answered automatically.");

        presenter.Answers.Enqueue("yes");
        RegressionCases.Check(await broker.AnswerAsync(Token(first), "",
            "Are you sure you want to continue connecting (yes/no/[fingerprint])? ", ct) == "yes" && presenter.Asked.Count == 5,
            "Host key confirmation was not asked.");

        // Background helpers may reuse a typed passphrase but never interrupt the user.
        using var helper = broker.Register(interactive: false);
        RegressionCases.Check(await broker.AnswerAsync(Token(helper), "", key, ct) == "corrected", "Helper did not reuse the passphrase.");
        RegressionCases.Check(await broker.AnswerAsync(Token(helper), "", password, ct) is null, "Helper answered a password.");
        RegressionCases.Check(await broker.AnswerAsync(Token(helper), "", "Enter passphrase for key '/k/other': ", ct) is null,
            "Helper asked for an unknown passphrase.");
        RegressionCases.Check(presenter.Asked.Count == 5, "A helper interrupted the user.");

        RegressionCases.Check(await broker.AnswerAsync("not-a-token", "", key, ct) is null, "Unknown token was answered.");
        first.Dispose();
        RegressionCases.Check(await broker.AnswerAsync(Token(first), "", key, ct) is null, "Released token was answered.");

        RegressionCases.Check(await broker.AnswerAsync(Token(third), "none", "Touch your security key", ct) == "" &&
            presenter.Output.Contains("Touch your security key"), "Notification was not shown.");
    }
}

internal sealed class AskpassPresenterLifetimeCase : IRegressionCase
{
    public string Name => "A05 askpass questions wait for a screen and survive a screen change";

    public async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = deadline.Token;
        await using var broker = AskpassBroker.Start(Environment.ProcessPath);
        using var registration = broker.Register(interactive: true);
        var token = registration.Environment[AskpassBroker.TokenVariable];

        broker.ReportOutput("A browser window should have opened at the following URL:");
        RegressionCases.Check(broker.HasPendingWork, "Output without a screen was not reported as pending.");

        var answer = broker.AnswerAsync(token, "", "Verification code: ", ct);
        await Task.Delay(50, ct);
        RegressionCases.Check(!answer.IsCompleted && broker.HasPendingWork, "A question was lost without a screen.");

        // The first screen closes while asking; the question moves to the next screen.
        var closing = new ScriptedPresenter { Block = true };
        var firstScreen = broker.Attach(closing);
        RegressionCases.Check(closing.Output.Count == 1, "Buffered output was not shown on the next screen.");
        await closing.Started.Task.WaitAsync(ct);
        firstScreen.Dispose();
        await Task.Delay(50, ct);
        RegressionCases.Check(!answer.IsCompleted && broker.HasPendingWork, "A question was dropped when its screen closed.");

        var next = new ScriptedPresenter();
        next.Answers.Enqueue("123456");
        using (broker.Attach(next))
            RegressionCases.Check(await answer.WaitAsync(ct) == "123456", "The question did not reach the next screen.");
        RegressionCases.Check(!broker.HasPendingWork, "Work remained pending after the answer.");
    }
}

internal sealed class AskpassClientRoundTripCase : IRegressionCase
{
    public string Name => "A06 askpass executable round trip, rejected token and withdrawn question";

    public async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var ct = deadline.Token;
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("No test executable path.");
        await using var broker = AskpassBroker.Start(executable);
        var presenter = new ScriptedPresenter();
        using var attached = broker.Attach(presenter);
        using var registration = broker.Register(interactive: true);

        presenter.Answers.Enqueue("pässphrase with spaces");
        var (code, output) = await RunClientAsync(executable, registration, null, "Enter passphrase for key '/k/a': ", ct);
        RegressionCases.Check(code == 0 && output == "pässphrase with spaces\n", $"Round trip failed: {code} '{output}'.");

        var (rejected, rejectedOutput) = await RunClientAsync(executable, registration, "forged", "anything: ", ct);
        RegressionCases.Check(rejected != 0 && rejectedOutput == "" && presenter.Asked.Count == 1, "A forged token was answered.");

        presenter.Answers.Enqueue(null);
        var (declined, declinedOutput) = await RunClientAsync(executable, registration, null, "Verification code: ", ct);
        RegressionCases.Check(declined != 0 && declinedOutput == "", "A declined question produced an answer.");

        // ssh giving up (the askpass process exits) withdraws the question.
        var waiting = new ScriptedPresenter { Block = true };
        attached.Dispose();
        using var second = broker.Attach(waiting);
        var info = ClientStartInfo(executable, registration, null, "Verification code: ");
        using var process = Process.Start(info)!;
        await waiting.Started.Task.WaitAsync(ct);
        process.Kill(entireProcessTree: true);
        await waiting.Cancelled.Task.WaitAsync(ct);
    }

    private static ProcessStartInfo ClientStartInfo(string executable, AskpassRegistration registration, string? token, string prompt)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true,
            StandardOutputEncoding = new UTF8Encoding(false)
        };
        info.ArgumentList.Add(prompt);
        registration.Apply(info);
        if (token is not null) info.Environment[AskpassBroker.TokenVariable] = token;
        return info;
    }

    private static async Task<(int Code, string Output)> RunClientAsync(string executable, AskpassRegistration registration,
        string? token, string prompt, CancellationToken ct)
    {
        using var process = Process.Start(ClientStartInfo(executable, registration, token, prompt))!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return (process.ExitCode, await output);
    }
}

internal sealed class AskpassDirectInteractionCase : IRegressionCase
{
    public string Name => "A07 askpass mode never hands the terminal over for transfers";

    public async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var queue = new TerminalInteractionQueue(direct: true);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = queue.RunAsync(async token => { started.SetResult(); await Task.Delay(20, token); return 5; }, deadline.Token);
        await started.Task.WaitAsync(deadline.Token);
        RegressionCases.Check(!queue.HasPending, "A direct handshake asked for terminal ownership.");
        RegressionCases.Check(await result == 5, "Direct handshake result lost.");

        // The real loopback fixture uses unencrypted disposable keys, so askpass
        // must stay silent while ssh runs without the console.
        if (Environment.GetEnvironmentVariable("MYSSH_TEST_HOST") is { Length: > 0 } host)
        {
            await using var broker = AskpassBroker.Start(Environment.ProcessPath);
            var presenter = new ScriptedPresenter();
            using var attached = broker.Attach(presenter);
            var previous = OpenSsh.Askpass;
            OpenSsh.Askpass = broker;
            try
            {
                var connection = new Connection(host, Environment.GetEnvironmentVariable("MYSSH_TEST_USER")!);
                await using var remote = await SftpFileSystem.ConnectAsync(connection, deadline.Token, queue);
                await using var sibling = await remote.CreateSiblingAsync(deadline.Token);
                await sibling.CanonicalAsync(".", deadline.Token);
                RegressionCases.Check(presenter.Asked.Count == 0, "Key authentication asked the user a question.");
            }
            finally { OpenSsh.Askpass = previous; }
        }
    }
}

internal sealed class ScriptedPresenter : IAskpassPresenter
{
    public Queue<string?> Answers { get; } = new();
    public List<AskpassPrompt> Asked { get; } = [];
    public List<string> Output { get; } = [];
    public bool Block { get; init; }
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async Task<string?> AskAsync(AskpassPrompt prompt, CancellationToken cancellationToken)
    {
        lock (Asked) Asked.Add(prompt);
        Started.TrySetResult();
        if (Block)
        {
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) { Cancelled.TrySetResult(); throw; }
        }
        lock (Asked) return Answers.Count > 0 ? Answers.Dequeue() : null;
    }

    public void ShowOutput(string line)
    {
        lock (Output) Output.Add(line);
    }
}
