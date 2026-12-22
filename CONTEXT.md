# Hitch

This context defines the language for Hitch's Windows, Linux and macOS shared-session tool and its agent-facing commands.

## Language

**Shared session**:
A Hitch-managed shell and its terminal input/output, available to the human using it and to Hitch commands run by the same operating-system user.
_Avoid_: Shared terminal (ambiguous between the terminal emulator and the shell session)

**Managed shell**:
The nested PowerShell/Command Prompt process on Windows or the `$SHELL` (Bash fallback) process on Linux and macOS started and supervised by Hitch inside a shared session.
_Avoid_: Current shell (suggests Hitch attaches to the shell that launched it)

**Session ID**:
The identifier used by Hitch commands to select one of the user's concurrent shared sessions.
_Avoid_: Terminal number (sounds like an OS-assigned console index)

**Managed terminal**:
The pseudoterminal (ConPTY on Windows, a `posix_spawn`-created pty on Unix) that hosts a managed shell behind one platform-neutral interface.
_Avoid_: PTY helper (the separate helper process no longer exists)

**Control channel**:
The same-user local IPC endpoint of a session host (a named pipe on Windows, a Unix-domain socket on Linux and macOS) over which Hitch commands inspect and drive a shared session.
_Avoid_: Server, port (nothing listens on the network)

**Transcript**:
The bounded, in-memory record of a shared session's recent terminal output that `capture` and `context` read; it is never written to disk and ends with the session.
_Avoid_: Log, output file (suggests persistent history)

**Session activity**:
What a shared session is doing now (idle at a prompt or running a foreground process), computed on demand when a command asks rather than tracked by polling.
_Avoid_: Busy flag, state file
