# Hitch

An independent C# implementation of Hitch's shared-session model, for Windows, Linux and macOS. The original project is [maxktz/hitch](https://github.com/maxktz/hitch) (MIT), which supports macOS and Linux but not Windows. This project is not affiliated with it.

Hitch launches a managed shell in a PTY, mirrors its input/output to the invoking terminal, and exposes same-user agent commands over local IPC. Windows uses ConPTY and an ACL-restricted named pipe; Linux and macOS spawn the shell on a pseudoterminal directly from C# (`posix_spawn`) and use a private Unix-domain socket. The Unix release is one self-contained executable. The session host keeps its transcript in memory only and does not poll while idle on Unix.

## Requirements

- Windows 10 version 1809 (build 17763) or newer, x64
- Linux x64 or arm64 with glibc 2.35 or newer (releases are built on Ubuntu 22.04)
- macOS arm64 or x64. macOS is experimental: only release builds test it, and it has not been tried by hand on a Mac.
- .NET 10 SDK to build

See [installation-unix.md](installation-unix.md) for Linux and macOS installation and setup, and [installation.md](installation.md) for Windows.

## Build and test

```sh
dotnet build Hitch.sln
dotnet test Hitch.sln
```

There are no native helpers to build on any platform.

## Publish for Windows x64

Both publishing modes produce a self-contained executable, so end users do **not** need to install the .NET runtime. The standard publish uses the .NET apphost plus bundled runtime; Native AOT compiles the app to native code and generally produces a much smaller executable. Neither mode changes the normal Release build.

Publish the standard self-contained single-file executable:

```powershell
dotnet publish src/Hitch/Hitch.csproj -c Release -r win-x64 --self-contained true -o artifacts/publish-standard
```

The output is `artifacts/publish-standard/hitch.exe`.

Publish the Native AOT build for any supported runtime identifier (`win-x64`, `linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`). Native AOT cannot cross-compile: build on the target OS and architecture (Linux needs `clang` and `zlib1g-dev`; macOS needs the Xcode command line tools):

```sh
dotnet publish src/Hitch/Hitch.csproj -c Release -r linux-x64 -p:PublishProfile=NativeAot -o artifacts/linux-x64
```

The `NativeAotLinux` profile is kept as an alias that defaults to `linux-x64`. Omitting `-r` builds for the host.

Publish the Native AOT executable using the dedicated profile:

```powershell
dotnet publish src/Hitch/Hitch.csproj -c Release -p:PublishProfile=NativeAot -o artifacts/publish-aot
```

The output is `artifacts/publish-aot/hitch.exe`. The `NativeAot` profile is self-contained and uses the host runtime identifier unless `-r` is given; it leaves ordinary Release and standard publishing unchanged.

Native AOT requires the .NET 10 SDK and the Visual C++ x64 native build toolchain (Visual Studio or Build Tools with the MSVC C++ build tools and Windows SDK). On this Windows environment, `vswhere.exe` and `link.exe` are installed but are not on `PATH`. For this installation, prepare the current shell before running the AOT publish command:

```powershell
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;${env:ProgramFiles(x86)}\Microsoft Visual Studio\2022\BuildTools\VC\Tools\MSVC\14.42.34433\bin\Hostx64\x64;$env:PATH"
```

If the MSVC version or Visual Studio edition differs, use the corresponding installed `Installer` directory and MSVC `bin\Hostx64\x64` directory. `vswhere.exe` must be discoverable on `PATH` for the Native AOT linker step.

## Install with PowerShell

On Windows 10 version 1809 or newer (Windows x64), run this in PowerShell:

```powershell
powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "`$script = (Invoke-WebRequest -UseBasicParsing 'https://raw.githubusercontent.com/kbohara315/hitch-cli-win/main/scripts/install.ps1').Content; Invoke-Expression `$script"
```

The installer downloads the latest Native AOT release and its SHA256 checksum from GitHub, verifies the executable, then installs it for the current user under `%LOCALAPPDATA%\Hitch`. It configures the existing PowerShell profiles, CMD wrapper, and user PATH, preserving backups. No .NET installation or administrator access is needed. Open a fresh PowerShell or Command Prompt window and type `hitch`.

Linux and macOS users can install with the script in [installation-unix.md](installation-unix.md). Releases are created by pushing a `v*` version tag; after every platform build and test passes, CI publishes `hitch.exe` and `hitch.exe.sha256`, plus `hitch-<rid>.tar.gz` and `.sha256` for `linux-x64`, `linux-arm64`, `osx-arm64` and `osx-x64`.

## Try it

```powershell
hitch.exe on --shell "$PSHOME\pwsh.exe"
```

Or start Command Prompt:

```powershell
hitch.exe on --shell "$env:ComSpec"
```

The managed prompt shows its session ID in green (for example, `#1`) so the active Hitch shell is visible at a glance.

While a session is active, other processes running as the same Windows user can use:

```powershell
hitch.exe status
hitch.exe context
hitch.exe capture -t <session-id> --tail 80
hitch.exe run -t <session-id> "dotnet test"
hitch.exe send-keys -t <session-id> C-c
hitch.exe kill <session-id>
```

`run` types the command, presses Enter and waits 60 seconds by default (`--wait SECONDS` changes it). It never forces. It takes one command line with no newlines: join commands with `;` or `&&`, or run a script file. Without `-t`, it works only when exactly one session is live. It ends with a line such as `[hitch] finished, exit 1 · session 2 · /path`. Exit status is reported in Bash and zsh only; PowerShell and CMD show none, so check the output.

If the user has a half-typed line in a session, every agent key is refused there, `C-c` included, and the user's text is left alone. Do not get around this with `--force`, `C-c` or `C-u`: ask the user or use another session. A busy refusal, while a command runs, shows that command and its last lines. Typeahead protection does not apply on Windows.

Limits: text typed inside a nested shell, an ssh session or a REPL is not tracked, so `C-c` and `C-u` still go through while that program runs. Only Enter and Ctrl+C unlock half-typed input; Ctrl+U does not. Other Ctrl/Alt shortcuts and function keys also lock until Enter or Ctrl+C. After Ctrl+V or Ctrl+Q, the next key never unlocks. After a single-key shell prompt (`read -n1`, `read -q`, zsh spelling-correction prompts, or `rm *` confirmations), agent input is refused until Enter or Ctrl+C. Hitch reads keys, not the editor: Enter that only accepts a completion or history menu, ends bash's Alt+P/Alt+N history search and recalls a line without running it, or continues an incomplete command in fish, bash, or zsh, still counts as submitted. After a user's Ctrl+O, agent input is refused until Enter or Ctrl+C. In PSReadLine and cmd, clearing the line with Esc leaves the session marked as half-typed until Enter or Ctrl+C.

Use `send-keys` for keys such as `C-c`, for restarting servers, and for answering a running program with `--force`. `send-keys --wait` accepts one submission unless `--force` is given; without `Enter` it reports `typed, not submitted`.

Run `hitch.exe setup` for an explicit, confirmed installation of the PowerShell profiles and CMD wrapper. Setup backs up modified files and adds its wrapper directory to the user PATH; `hitch.exe setup --yes` skips only the confirmation prompt. The built-in `hitch.exe --skill` prints agent instructions. Install the agent skill separately with `hitch setup skill`.

## Install the agent skill

To teach Claude Code, Codex and OpenCode to use your shared terminals:

```
hitch setup skill
```

It writes the skill to `~/.claude/skills/hitch` (Claude Code) and `~/.agents/skills/hitch` (Codex and OpenCode), and backs up a different version it replaces. Restart the agent afterwards. Run it again after updating Hitch. `hitch --skill` prints the same text, whose source is the root `SKILL.md`.

Windows keeps session metadata under `%LOCALAPPDATA%\Hitch\sessions`. Linux and macOS keep a socket and metadata in the session directory under `$XDG_RUNTIME_DIR` when it is set, otherwise in `${XDG_STATE_HOME:-~/.local/state}/hitch-cli-win/sessions`. Transcripts are held in memory (a 1 MB ring per session) and never written to disk. Active data is removed when the managed shell ends. Read commands such as `context` and `status` never delete session data; stale session directories are cleaned up when a new session starts.

## Platform support

Windows sessions use PowerShell or Command Prompt inside ConPTY. Linux and macOS sessions use an interactive child shell (`$SHELL`, falling back to Bash) on a pseudoterminal created by Hitch itself; terminal resize, Ctrl-C, session stop, same-user IPC, cwd markers, and process-group cleanup are supported. Session sockets are private to the current user. `hitch setup` adds a shell function to `~/.bashrc` and, for zsh users, `~/.zshrc`. `run` reports completion reliably in Bash and zsh. Windows ARM64 is not supported.

Scripts for comparing builds are in [benchmarks/](benchmarks/README.md).
