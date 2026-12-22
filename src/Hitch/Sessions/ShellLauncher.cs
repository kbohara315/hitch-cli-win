using Hitch.Terminals;

namespace Hitch.Sessions;

/// <summary>Picks the managed shell and prepares everything it needs: arguments, bootstrap files, the hitch shim, environment.</summary>
internal static class ShellLauncher
{
    public static ShellLaunch Prepare(string? requestedShell, string sessionId, string controlAddress,
        string sessionDirectory, string hostExecutable, string workingDirectory)
    {
        var executable = Resolve(requestedShell);
        var name = Path.GetFileNameWithoutExtension(executable);
        var isPowerShell = name.Equals("pwsh", StringComparison.OrdinalIgnoreCase)
                           || name.Equals("powershell", StringComparison.OrdinalIgnoreCase);
        var isCmd = name.Equals("cmd", StringComparison.OrdinalIgnoreCase);
        var environment = new Dictionary<string, string?>
        {
            ["HITCH_SESSION"] = sessionId,
            ["HITCH_PIPE"] = controlAddress,
            ["HITCH_HOST_PID"] = Environment.ProcessId.ToString(),
            ["HITCH_EXE"] = hostExecutable,
            ["PATH"] = sessionDirectory + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
        };

        string[] arguments;
        if (isPowerShell)
        {
            var bootstrap = Path.Combine(sessionDirectory, "prompt.ps1");
            WriteFile(bootstrap, PowerShellBootstrap);
            arguments = ["-NoLogo", "-NoExit", "-File", bootstrap];
        }
        else
        {
            WriteFile(Path.Combine(sessionDirectory, OperatingSystem.IsWindows() ? "hitch.cmd" : "hitch"),
                OperatingSystem.IsWindows()
                    ? "@echo off\r\n\"%HITCH_EXE%\" %*\r\nexit /b %ERRORLEVEL%\r\n"
                    : "#!/bin/sh\nexec \"$HITCH_EXE\" \"$@\"\n",
                executable: true);
            if (isCmd)
            {
                arguments = ["/Q"];
                environment["PROMPT"] = "$E]7;file://localhost/$P$E\\$S$E[32m#" + sessionId + "$E[0m$S"
                                        + (Environment.GetEnvironmentVariable("PROMPT") ?? "$P$G");
            }
            else if (name == "bash")
            {
                var bootstrap = Path.Combine(sessionDirectory, "bashrc");
                WriteFile(bootstrap, BashBootstrap);
                arguments = ["--rcfile", bootstrap, "-i"]; // bash wants long options before -i
            }
            else if (name == "zsh")
            {
                var bootstrap = Path.Combine(sessionDirectory, "zsh");
                SessionStore.CreatePrivateDirectory(bootstrap);
                WriteFile(Path.Combine(bootstrap, ".zshenv"), ZshEnvBootstrap);
                WriteFile(Path.Combine(bootstrap, ".zprofile"), ZshProfileBootstrap);
                WriteFile(Path.Combine(bootstrap, ".zshrc"), ZshRcBootstrap);
                WriteFile(Path.Combine(bootstrap, ".zlogin"), ZshLoginBootstrap);
                environment["ZDOTDIR"] = bootstrap;
                var userZdotdir = Environment.GetEnvironmentVariable("ZDOTDIR");
                environment["HITCH_USER_ZDOTDIR"] = userZdotdir ?? Environment.GetEnvironmentVariable("HOME") ?? "";
                environment["HITCH_USER_ZDOTDIR_SET"] = userZdotdir is null ? "0" : "1";
                arguments = ["-i"];
            }
            else arguments = OperatingSystem.IsWindows() ? [] : ["-i"];
        }
        return new ShellLaunch(executable, arguments, workingDirectory, environment);
    }

    private static string Resolve(string? requested)
    {
        var explicitShell = requested ?? Environment.GetEnvironmentVariable("HITCH_SHELL");
        if (explicitShell is { Length: > 0 })
            return ResolveExecutable(explicitShell);
        if (OperatingSystem.IsWindows())
            return WindowsTerminal.FindInvokingShell()
                   ?? FindOnPath("pwsh.exe") ?? FindOnPath("powershell.exe")
                   ?? Environment.GetEnvironmentVariable("ComSpec") ?? "cmd.exe";
        if (Environment.GetEnvironmentVariable("SHELL") is { Length: > 0 } login && File.Exists(login))
            return login;
        return (OperatingSystem.IsMacOS() ? FindOnPath("zsh") : null) ?? ResolveExecutable("bash");
    }

    private static string ResolveExecutable(string candidate) =>
        Path.IsPathFullyQualified(candidate) && File.Exists(candidate) ? Path.GetFullPath(candidate)
        : FindOnPath(candidate) ?? throw new FileNotFoundException($"Could not find shell executable '{candidate}' on PATH.");

    private static string? FindOnPath(string executable)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var candidate = Path.Combine(directory.Trim('"'), executable);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static void WriteFile(string path, string text, bool executable = false)
    {
        using var file = SessionStore.CreatePrivateFile(path, FileMode.Create, executable);
        file.Write(System.Text.Encoding.UTF8.GetBytes(text));
    }

    // $PWD is percent-encoded only for '%', which the marker parser decodes; the hook runs no subprocess.
    internal const string BashBootstrap = """
        [[ -r ~/.bashrc ]] && source ~/.bashrc
        __hitch_commands=("${PROMPT_COMMAND[@]-}")
        __hitch_tag='\[\e[32m\]#'$HITCH_SESSION'\[\e[0m\] '
        __hitch_prompt() {
            local __hitch_command __hitch_status=$?
            for __hitch_command in "${__hitch_commands[@]}"; do
                __hitch_restore_status() { return "$1"; }
                if __hitch_restore_status "$__hitch_status"; then
                    if eval "$__hitch_command"; then :; else :; fi
                else
                    if eval "$__hitch_command"; then :; else :; fi
                fi
            done
            printf '\033]7;exit:%d\007' "$__hitch_status"
            printf '\033]7;file://localhost%s\007' "${PWD//%/%25}"
            [[ $PS1 == "$__hitch_tag"* ]] || PS1=$__hitch_tag$PS1
        }
        PROMPT_COMMAND=__hitch_prompt
        # An alias of the same name (upstream Hitch installs one) would make the definitions below a syntax error.
        unalias hitch unhitch 2>/dev/null || true
        hitch() { "$HITCH_EXE" "$@"; }
        unhitch() { hitch off; }
        """;

    internal const string ZshEnvBootstrap = """
        __hitch_bootstrap_zdotdir=$ZDOTDIR
        __hitch_user_zdotdir=${HITCH_USER_ZDOTDIR:-$HOME}
        __hitch_user_zdotdir_set=${HITCH_USER_ZDOTDIR_SET:-0}
        unset HITCH_USER_ZDOTDIR HITCH_USER_ZDOTDIR_SET
        if [[ $__hitch_user_zdotdir_set == 1 ]]; then ZDOTDIR=$__hitch_user_zdotdir; else unset ZDOTDIR; fi
        [[ -r "$__hitch_user_zdotdir/.zshenv" ]] && source "$__hitch_user_zdotdir/.zshenv"
        if (( ${+ZDOTDIR} )); then __hitch_user_zdotdir=$ZDOTDIR; __hitch_user_zdotdir_set=1
        else __hitch_user_zdotdir=$HOME; __hitch_user_zdotdir_set=0; fi
        ZDOTDIR=$__hitch_bootstrap_zdotdir
        """;

    internal const string ZshProfileBootstrap = """
        __hitch_bootstrap_zdotdir=$ZDOTDIR
        if [[ $__hitch_user_zdotdir_set == 1 ]]; then ZDOTDIR=$__hitch_user_zdotdir; else unset ZDOTDIR; fi
        [[ -r "$__hitch_user_zdotdir/.zprofile" ]] && source "$__hitch_user_zdotdir/.zprofile"
        if (( ${+ZDOTDIR} )); then __hitch_user_zdotdir=$ZDOTDIR; __hitch_user_zdotdir_set=1
        else __hitch_user_zdotdir=$HOME; __hitch_user_zdotdir_set=0; fi
        ZDOTDIR=$__hitch_bootstrap_zdotdir
        """;

    internal const string ZshRcBootstrap = """
        __hitch_bootstrap_zdotdir=$ZDOTDIR
        if [[ -n ${HISTFILE-} && "$HISTFILE" == "$__hitch_bootstrap_zdotdir/"* ]]; then
            HISTFILE=$__hitch_user_zdotdir/${HISTFILE##*/}
        fi
        if [[ $__hitch_user_zdotdir_set == 1 ]]; then ZDOTDIR=$__hitch_user_zdotdir; else unset ZDOTDIR; fi
        [[ -r "$__hitch_user_zdotdir/.zshrc" ]] && source "$__hitch_user_zdotdir/.zshrc"
        if (( ${+ZDOTDIR} )); then __hitch_user_zdotdir=$ZDOTDIR; __hitch_user_zdotdir_set=1
        else __hitch_user_zdotdir=$HOME; __hitch_user_zdotdir_set=0; fi
        ZDOTDIR=$__hitch_bootstrap_zdotdir
        function __hitch_precmd {
            local __hitch_status=$?
            printf '\033]7;exit:%d\007' $__hitch_status
            printf '\033]7;file://localhost%s\007' "${PWD//%/%25}"
            return 0
        }
        precmd_functions+=(__hitch_precmd)
        if [[ -o login ]]; then
            ZDOTDIR=$__hitch_bootstrap_zdotdir
        elif [[ $__hitch_user_zdotdir_set == 1 ]]; then
            ZDOTDIR=$__hitch_user_zdotdir
        else
            unset ZDOTDIR
        fi
        unalias hitch unhitch 2>/dev/null || true
        function hitch { "$HITCH_EXE" "$@" }
        function unhitch { hitch off }
        """;

    internal const string ZshLoginBootstrap = """
        __hitch_bootstrap_zdotdir=$ZDOTDIR
        if [[ $__hitch_user_zdotdir_set == 1 ]]; then ZDOTDIR=$__hitch_user_zdotdir; else unset ZDOTDIR; fi
        [[ -r "$__hitch_user_zdotdir/.zlogin" ]] && source "$__hitch_user_zdotdir/.zlogin"
        if (( ${+ZDOTDIR} )); then __hitch_user_zdotdir=$ZDOTDIR; __hitch_user_zdotdir_set=1
        else __hitch_user_zdotdir=$HOME; __hitch_user_zdotdir_set=0; fi
        if [[ $__hitch_user_zdotdir_set == 1 ]]; then ZDOTDIR=$__hitch_user_zdotdir; else unset ZDOTDIR; fi
        """;

    internal const string PowerShellBootstrap = """
        $global:__hitchManagedOriginalPrompt = (Get-Command prompt -CommandType Function).ScriptBlock
        function global:prompt {
            $cwd = [uri]::EscapeDataString((Get-Location).Path)
            [Console]::Write("$([char]27)]7;file://localhost/$cwd$([char]7)")
            $basePrompt = & $global:__hitchManagedOriginalPrompt
            if ($env:HITCH_SESSION) { return "$([char]27)[32m#$($env:HITCH_SESSION)$([char]27)[0m $basePrompt" }
            return $basePrompt
        }
        function global:hitch {
            param([Parameter(ValueFromRemainingArguments = $true)][string[]] $HitchArgs)
            & $env:HITCH_EXE @HitchArgs
            return $LASTEXITCODE
        }
        function global:unhitch { hitch off }
        try {
            Set-PSReadLineKeyHandler -Chord 'Ctrl+\' -BriefDescription 'Stop Hitch session' -ScriptBlock { & $env:HITCH_EXE off }
        } catch { }
        """;
}
