# Install Hitch on Linux and macOS

Supported platforms: Linux x64 and arm64 with glibc 2.35 or newer (releases are built on Ubuntu 22.04; e.g. Ubuntu 22.04+, Debian 12+), and macOS on Apple silicon (arm64) or Intel (x64). macOS support is experimental: pull requests do not test it (only release builds do) and it has not been tried by hand on a Mac, so please report problems.

Install `bash`, `tar` and `curl`; checksums use `sha256sum` or `shasum -a 256`, whichever exists. No administrator privileges, .NET runtime, or ICU libraries are needed: the release is a single Native AOT executable with invariant globalization.

```bash
curl -fsSL https://raw.githubusercontent.com/kbohara315/hitch-cli-win/main/scripts/install.sh | bash
```

The installer picks the archive for your OS and CPU (`hitch-linux-x64`, `hitch-linux-arm64`, `hitch-osx-arm64`, `hitch-osx-x64`), verifies its checksum, installs `hitch` under `~/.local/lib/hitch` (removing a stale `hitch-pty` left by older releases), and runs `hitch setup --yes`. Ensure `~/.local/bin` is on `PATH`, then restart your shell.

## Shell integration

`hitch setup` adds a function to `~/.bashrc` and, for zsh users (the default shell on macOS), to `~/.zshrc`. The block is delimited by `# >>> hitch-cli-win shell integration >>>` markers; a block from the original Rust Hitch is left alone. macOS Terminal starts login shells, which read `~/.zprofile` rather than `.bashrc`; zsh is covered by `~/.zshrc`, and Bash users on macOS should source `~/.bashrc` from `~/.bash_profile`.

Start a shared session with `hitch` (or `hitch on`); the session shell follows `$SHELL` and falls back to Bash. The wrapper returns to the invoking shell and restores the managed shell's final working directory. While the session is running, use `hitch status`, `hitch context`, `hitch capture`, `hitch send-keys`, and `hitch off` from another shell owned by the same user.

## Install the agent skill

```
hitch setup skill
```

It writes the skill to `~/.claude/skills/hitch` (Claude Code) and `~/.agents/skills/hitch` (Codex and OpenCode), and backs up a different version it replaces. Restart the agent afterwards. Run it again after updating Hitch.

## Where data lives

The session socket and metadata live in the session directory under `$XDG_RUNTIME_DIR` when it is set; otherwise in `${XDG_STATE_HOME:-~/.local/state}/hitch-cli-win/sessions` (macOS usually has no `XDG_RUNTIME_DIR`, so it uses the fallback). Directories are created with owner-only access. Transcripts are kept in memory only (1 MB per session), so nothing you typed or saw is written to disk.

## Build from source

Native AOT must be built on the target OS and CPU. Linux needs `clang` and `zlib1g-dev`; macOS needs the Xcode command line tools.

```bash
dotnet test Hitch.sln -c Release
dotnet publish src/Hitch/Hitch.csproj -c Release -p:PublishProfile=NativeAot -o artifacts/hitch
```

Add `-r <rid>` (`linux-x64`, `linux-arm64`, `osx-arm64`, `osx-x64`) to name the target explicitly; it defaults to the build host. Some tests start zsh, so install it on Linux (`apt-get install zsh`).
