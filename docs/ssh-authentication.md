# SSH authentication inside my-ssh

## Problem

Every transfer opens its own SFTP session, which starts a new OpenSSH `ssh`
process. Without an SSH agent, each of those processes asks for the key
passphrase again. To keep those prompts visible, my-ssh currently stops the
file manager, switches to a blank authentication screen, lets `ssh` read the
terminal, and starts the file manager again. Users see this as the screen
briefly turning black whenever a copy starts.

Running `ssh` on the same console as the file manager has further side effects:
OpenSSH (and MSYS/Cygwin builds of it) change the shared console modes while
they run, which the terminal UI depends on.

## Requirements

- Works on a machine with nothing configured: no SSH agent, no
  `ControlMaster`, no extra programs. Only OpenSSH `ssh` in `PATH`.
- A key passphrase is typed once per my-ssh run, not once per transfer.
- The file manager keeps running while a transfer authenticates.
- Messages that `ssh` or a `ProxyCommand` print (for example the Cloudflare
  Access login URL printed by `cloudflared`) are visible.
- Nothing is written to disk, and nothing is answered automatically that the
  user has not already answered in this run.

Rejected alternatives: an SSH agent (requires setup); OpenSSH connection
multiplexing (not supported by Windows OpenSSH); starting a private
`ssh-agent` (Windows OpenSSH cannot run it without administrator rights);
an agent inside my-ssh (requires reimplementing key decryption and Ed25519
signing); multiplexing every transfer over one SFTP session (cancelling a
request closes its session, and all transfers would share one channel).

## Design

### Askpass instead of the terminal

OpenSSH 8.4 and later ask for passphrases, passwords, host-key confirmation and
keyboard-interactive answers through the program named in `SSH_ASKPASS` when
`SSH_ASKPASS_REQUIRE=force` is set. my-ssh points `SSH_ASKPASS` at its own
executable. Every `ssh` that my-ssh starts in this mode:

- runs without the my-ssh console (`CreateNoWindow` on Windows), so it cannot
  change the console modes the UI relies on;
- has standard error redirected to my-ssh;
- receives `SSH_ASKPASS`, `SSH_ASKPASS_REQUIRE=force` and two my-ssh variables:
  the broker endpoint and a random per-process token.

When `ssh` needs an answer it starts `my-ssh` with the prompt as its only
argument. my-ssh recognises this by the broker variables, sends the token and
the prompt to the running my-ssh instance, prints the answer it receives, and
exits. It never touches the terminal.

### Broker

The running my-ssh instance owns an `AskpassBroker`:

- It listens on a named pipe that only the current user can open
  (`PipeOptions.CurrentUserOnly`; a Unix domain socket in a private directory
  on Linux). The pipe name is random per run.
- Each `ssh` process gets its own random token. Requests with an unknown token
  are rejected. The token identifies which `ssh` process is asking.
- Requests are answered one at a time, so only one prompt is ever visible.
- If the asking `ssh` exits, its pending request is withdrawn.

### Prompt kinds and automatic answers

| Prompt | Recognised by | Shown as | Remembered |
|---|---|---|---|
| Key passphrase | `Enter passphrase for key '<path>':` | hidden input | yes, per key path, in memory for this run |
| Password | ends with `password:` | hidden input | no |
| Host key confirmation | contains `(yes/no` | full text with Yes / No | no |
| Notification | `SSH_ASKPASS_PROMPT=none` | status message | no |
| Confirmation | `SSH_ASKPASS_PROMPT=confirm` | full text with Yes / No | no |
| Anything else | | hidden input | no |

Rules for remembered passphrases:

- A passphrase is answered automatically only if the user typed it earlier in
  this run for the same key path.
- If the same `ssh` process asks for the same key again after an answer, the
  answer was wrong (OpenSSH asks again after a bad passphrase). The remembered
  value is discarded and the user is asked; it is never retried automatically.
- Passwords and host keys are never answered automatically, so a wrong value
  is never sent to a server repeatedly.
- Remembered passphrases live only in process memory and are discarded when
  my-ssh exits.

Background helpers that must never interrupt the user (the server-side
checksum used to verify large files) are marked non-interactive: they receive
remembered passphrases but any other prompt is declined, and the helper falls
back to its existing slower path.

### Where prompts appear

- While the file manager (or any Terminal.Gui screen) is running, prompts are
  dialogs on top of it. The file manager keeps running.
- Before the file manager starts (the first connection) and during an explicit
  reconnect, the existing authentication screen is used, but my-ssh reads the
  answer itself instead of handing the terminal to `ssh`.
- If a prompt arrives while neither is available it waits until one is.

### Messages from ssh and ProxyCommand

Standard error of every `ssh` is read continuously (so a full pipe can never
block `ssh`) and passed to the active screen:

- In the file manager, the latest line is shown in the status line.
- A Cloudflare Access login notice (`A browser window should have opened at the
  following URL:` followed by an `https://` URL whose path starts with
  `/cdn-cgi/access/`) is shown in a dialog with the URL as text. my-ssh never
  opens URLs itself; `cloudflared` opens the browser as it does today.
- On the authentication screen, lines are printed as they arrive.

### Compatibility fallback

The askpass mode is used only when `ssh -V` reports OpenSSH 8.4 or later.
Otherwise, or if the broker cannot start, my-ssh keeps the current behaviour:
the terminal is handed to `ssh` on the authentication screen. Setting
`MYSSH_TERMINAL_AUTH=1` forces that behaviour as an escape hatch.

The checksum helper (`RemoteFileDigest`) runs with `-oBatchMode=yes` in the
terminal mode. In askpass mode it runs with password and keyboard-interactive
authentication disabled and a non-interactive registration, so it can reuse a
passphrase typed in this run but never asks the user or sends an empty
password to the server. Interactive
`ssh` sessions opened from the Action menu are unchanged: they are real
terminal sessions.

## Verification

Automated (no network, no real credentials):

- prompt classification and the remembered-passphrase rules, including the
  wrong-passphrase and password cases;
- broker round trip through the real `my-ssh` executable acting as askpass,
  including rejected tokens and a withdrawn request;
- OpenSSH version parsing for the fallback;
- detection of the Cloudflare Access login notice;
- the existing regression cases and the loopback OpenSSH integration test in CI.

Manual, with a passphrase-protected key and no agent: connect, type the
passphrase once, start several copies, and confirm that the screen does not
switch and no further prompt appears.
