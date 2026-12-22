using Hitch.Sessions;
using Xunit;

namespace Hitch.Tests;

public sealed class ShellLauncherTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "hitch launcher " + Guid.NewGuid().ToString("N"));

    public ShellLauncherTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private Hitch.Terminals.ShellLaunch Prepare(string shell) =>
        ShellLauncher.Prepare(shell, "7", "address", _directory, "/opt/hitch", "/work");

    [Fact]
    public void BashGetsTheRcfileAsOneArgumentWithLongOptionsFirstAndTheSessionEnvironment()
    {
        if (OperatingSystem.IsWindows()) return;
        var launch = Prepare("bash");
        Assert.Equal(["--rcfile", Path.Combine(_directory, "bashrc"), "-i"], launch.Arguments);
        Assert.Equal("/work", launch.WorkingDirectory);
        Assert.Equal("7", launch.Environment["HITCH_SESSION"]);
        Assert.Equal("address", launch.Environment["HITCH_PIPE"]);
        Assert.Equal("/opt/hitch", launch.Environment["HITCH_EXE"]);
        Assert.StartsWith(_directory + Path.PathSeparator, launch.Environment["PATH"], StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(_directory, "hitch")));
        var bootstrap = File.ReadAllText(Path.Combine(_directory, "bashrc"));
        Assert.Contains("${PWD//%/%25}", bootstrap, StringComparison.Ordinal);
        Assert.Contains("unalias hitch unhitch", bootstrap, StringComparison.Ordinal);
        Assert.Contains("exit:%d", bootstrap, StringComparison.Ordinal);
    }

    [Fact]
    public void OtherShellsGetNoBootstrapAndOnlyTheShim()
    {
        if (OperatingSystem.IsWindows()) return;
        var launch = Prepare("sh");
        Assert.Equal(["-i"], launch.Arguments);
        Assert.Equal(["hitch"], Directory.GetFiles(_directory).Select(Path.GetFileName));
    }

    [Fact]
    public void MissingShellIsReportedByName()
    {
        var error = Assert.Throws<FileNotFoundException>(() => Prepare("no-such-shell-xyz"));
        Assert.Contains("no-such-shell-xyz", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BashBootstrapEmitsAPercentEncodedMarkerAndPrefixesThePromptOnce()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/bash")) return;
        var weird = Path.Combine(_directory, "100% sure");
        Directory.CreateDirectory(weird);
        Prepare("bash");
        var start = new System.Diagnostics.ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, WorkingDirectory = weird };
        start.Environment["HITCH_SESSION"] = "7";
        start.Environment["HOME"] = _directory; // no .bashrc
        start.ArgumentList.Add("--rcfile");
        start.ArgumentList.Add(Path.Combine(_directory, "bashrc"));
        start.ArgumentList.Add("-ic");
        start.ArgumentList.Add("__hitch_prompt; (exit 7); __hitch_prompt; printf '|PS1:%s' \"$PS1\"");
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Contains("\u001b]7;file://localhost" + (weird.StartsWith("/var/", StringComparison.Ordinal) && OperatingSystem.IsMacOS() ? "/private" : "") + weird.Replace("%", "%25") + "\a", output, StringComparison.Ordinal);
        Assert.Equal(1, output.Split("#7").Length - 1);
        Assert.Contains("\u001b]7;exit:7\a", output, StringComparison.Ordinal);
        Assert.Contains("\u001b]7;exit:0\a", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BashRestoresCommandStatusForEveryUserPromptCommand()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/bash")) return;
        var home = Path.Combine(_directory, "bash-home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".bashrc"), "PROMPT_COMMAND='printf \"USER:%s;\" \"$?\"'\n");
        Prepare("bash");
        var start = new System.Diagnostics.ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, WorkingDirectory = _directory };
        start.Environment["HITCH_SESSION"] = "7";
        start.Environment["HOME"] = home;
        start.ArgumentList.Add("--rcfile");
        start.ArgumentList.Add(Path.Combine(_directory, "bashrc"));
        start.ArgumentList.Add("-ic");
        start.ArgumentList.Add("(exit 7); __hitch_prompt");
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Contains("USER:7;", output, StringComparison.Ordinal);
        Assert.Contains("\u001b]7;exit:7\a", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BashPromptHookSurvivesErrexitAndDoesNotShadowUserVariables()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/bin/bash")) return;
        var home = Path.Combine(_directory, "bash-errexit-home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".bashrc"),
            "set -e\nPROMPT_COMMAND='printf \"USER:%s|VARS:%s|%s;\" \"$?\" \"${status-unset}\" \"${c-unset}\"'\n");
        Prepare("bash");
        var start = new System.Diagnostics.ProcessStartInfo("/bin/bash") { RedirectStandardOutput = true, WorkingDirectory = _directory };
        start.Environment["HITCH_SESSION"] = "7";
        start.Environment["HOME"] = home;
        start.ArgumentList.Add("--rcfile");
        start.ArgumentList.Add(Path.Combine(_directory, "bashrc"));
        start.ArgumentList.Add("-ic");
        start.ArgumentList.Add("false && true; __hitch_prompt; printf 'AFTER'");
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("USER:1|", output, StringComparison.Ordinal);
        Assert.Contains("VARS:unset|unset;", output, StringComparison.Ordinal);
        Assert.Contains("AFTER", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ZshBootstrapLoadsUserFilesPreservesStatusHistoryAndZdotdir()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/zsh")) return;
        var home = Path.Combine(_directory, "zsh-home");
        Directory.CreateDirectory(home);
        var loaded = Path.Combine(_directory, "loaded");
        var hook = Path.Combine(_directory, "hook-status");
        File.WriteAllText(Path.Combine(home, ".zshenv"), $"print -r -- env >> '{loaded}'\n");
        File.WriteAllText(Path.Combine(home, ".zshrc"), $"setopt nounset\nprint -r -- rc >> '{loaded}'\nHISTFILE=${{ZDOTDIR:-$HOME}}/.zsh_history\nSAVEHIST=10\nHISTSIZE=10\nfunction user_prompt {{ print -r -- \"$?\" >> '{hook}'; print -n -- 'SLOW-HOOK'; sleep 0.05 }}\nprecmd_functions+=(user_prompt)\n");
        var launch = Prepare("zsh");
        Assert.Equal(["-i"], launch.Arguments);
        Assert.Equal(Path.Combine(_directory, "zsh"), launch.Environment["ZDOTDIR"]);
        Assert.Equal([".zshenv"], Directory.GetFiles(Path.Combine(_directory, "zsh")).Select(Path.GetFileName));
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/zsh") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _directory };
        start.Environment["HOME"] = home;
        start.Environment["ZDOTDIR"] = launch.Environment["ZDOTDIR"]!;
        start.Environment["HITCH_USER_ZDOTDIR"] = home;
        start.Environment["HITCH_USER_ZDOTDIR_SET"] = "0";
        start.Environment["HISTFILE"] = Path.Combine(launch.Environment["ZDOTDIR"]!, ".zsh_history");
        start.Environment["HITCH_SESSION"] = "7";
        start.Environment["HITCH_EXE"] = "/opt/hitch";
        start.ArgumentList.Add("-ic");
        start.ArgumentList.Add("__hitch_install_prompt_hook; if (exit 7); then :; else for __hitch_test_hook in $precmd_functions; do $__hitch_test_hook; done; fi; if (true); then for __hitch_test_hook in $precmd_functions; do $__hitch_test_hook; done; fi; print -r -- \"ZDOT:${+ZDOTDIR}:${ZDOTDIR-unset} HIST:${HISTFILE// /__SPACE__} CHILD:$(zsh -ic 'print -r -- ${ZDOTDIR-unset}') VARS:$(zsh -c 'print -r -- ${+HITCH_USER_ZDOTDIR}:${+HITCH_USER_ZDOTDIR_SET}:${+__hitch_user_zdotdir}')\"");
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("env", File.ReadAllText(loaded), StringComparison.Ordinal);
        Assert.Contains("rc", File.ReadAllText(loaded), StringComparison.Ordinal);
        Assert.Equal(["7", "0"], File.ReadAllLines(hook));
        Assert.Contains("\u001b]7;exit:7\a\u001b]7;file://localhost", output, StringComparison.Ordinal);
        Assert.Contains("\u001b]7;exit:0\a\u001b]7;file://localhost", output, StringComparison.Ordinal);
        Assert.True(output.IndexOf("SLOW-HOOK", StringComparison.Ordinal) < output.IndexOf("\u001b]7;exit:7\a", StringComparison.Ordinal), output);
        Assert.Contains("ZDOT:0:unset", output, StringComparison.Ordinal);
        Assert.Contains("CHILD:unset", output, StringComparison.Ordinal);
        Assert.Contains("VARS:0:0:0", output, StringComparison.Ordinal);
        var history = System.Text.RegularExpressions.Regex.Match(output, @"HIST:(\S+)");
        Assert.True(history.Success, $"HISTFILE missing; output: {output}; stderr: {error}");
        Assert.Equal(Path.Combine(home, ".zsh_history").Replace(" ", "__SPACE__", StringComparison.Ordinal), history.Groups[1].Value);
        Assert.Equal([".zshenv"], Directory.GetFiles(Path.Combine(_directory, "zsh")).Select(Path.GetFileName));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_directory, "zsh"), "*zcompdump*"));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(_directory, "zsh"), "*zsh_history*"));
    }

    [Fact]
    public async Task ZshHonorsZdotdirChangedByUsersZshenv()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/zsh")) return;
        var home = Path.Combine(_directory, "zsh-home");
        var custom = Path.Combine(_directory, "custom-zdotdir");
        Directory.CreateDirectory(home);
        Directory.CreateDirectory(custom);
        var loaded = Path.Combine(_directory, "loaded-custom");
        File.WriteAllText(Path.Combine(custom, ".zshenv"), $"print -r -- custom-env >> '{loaded}'\nZDOTDIR='{home}'\n");
        File.WriteAllText(Path.Combine(home, ".zshrc"), $"print -r -- home-rc >> '{loaded}'\n");
        var launch = Prepare("zsh");
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/zsh") { RedirectStandardOutput = true, WorkingDirectory = _directory };
        start.Environment["HOME"] = home;
        start.Environment["ZDOTDIR"] = launch.Environment["ZDOTDIR"]!;
        start.Environment["HITCH_USER_ZDOTDIR"] = custom;
        start.Environment["HITCH_USER_ZDOTDIR_SET"] = "1";
        start.Environment["HITCH_SESSION"] = "7";
        start.Environment["HITCH_EXE"] = "/opt/hitch";
        start.ArgumentList.Add("-ic");
        start.ArgumentList.Add("print -r -- \"ZDOT:$ZDOTDIR CHILD:$(zsh -c 'print -r -- $ZDOTDIR')\"");
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("custom-env", File.ReadAllText(loaded), StringComparison.Ordinal);
        Assert.Contains("home-rc", File.ReadAllText(loaded), StringComparison.Ordinal);
        Assert.Contains("ZDOT:" + home, output, StringComparison.Ordinal);
        Assert.Contains("CHILD:" + home, output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ZshPrecmdArrayReplacementGracefullyFallsBackWithoutMarkers()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/zsh")) return;
        var home = Path.Combine(_directory, "zsh-replace-home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".zshrc"), "function user_prompt { print -r -- user }\nprecmd_functions=(user_prompt)\n");
        var launch = Prepare("zsh");
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/zsh") { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["HOME"] = home;
        start.Environment["ZDOTDIR"] = launch.Environment["ZDOTDIR"]!;
        start.Environment["HITCH_USER_ZDOTDIR"] = home;
        start.Environment["HITCH_USER_ZDOTDIR_SET"] = "1";
        start.Environment["HITCH_SESSION"] = "7";
        start.Environment["HITCH_EXE"] = "/opt/hitch";
        start.ArgumentList.Add("-ic");
        start.ArgumentList.Add("for __hitch_test_hook in $precmd_functions; do $__hitch_test_hook; done");
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("user", output, StringComparison.Ordinal);
        Assert.DoesNotContain("\u001b]7;exit:", output, StringComparison.Ordinal);
        Assert.Empty(error);
    }

    [Fact]
    public async Task ZshSupportsAddZshHookRegistration()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/zsh")) return;
        var home = Path.Combine(_directory, "zsh-add-hook-home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".zshrc"),
            "autoload -Uz add-zsh-hook\nfunction user_prompt { print -n -- USER-HOOK; return 0 }\nadd-zsh-hook precmd user_prompt\n");
        var launch = Prepare("zsh");
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/zsh") { RedirectStandardOutput = true, WorkingDirectory = _directory };
        start.Environment["HOME"] = home;
        start.Environment["ZDOTDIR"] = launch.Environment["ZDOTDIR"]!;
        start.Environment["HITCH_USER_ZDOTDIR"] = home;
        start.Environment["HITCH_USER_ZDOTDIR_SET"] = "1";
        start.Environment["HITCH_SESSION"] = "7";
        start.Environment["HITCH_EXE"] = "/opt/hitch";
        start.ArgumentList.Add("-ic");
        start.ArgumentList.Add("__hitch_install_prompt_hook; for __hitch_test_hook in $precmd_functions; do $__hitch_test_hook; done");
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.True(output.IndexOf("USER-HOOK", StringComparison.Ordinal) < output.IndexOf("\u001b]7;exit:", StringComparison.Ordinal), output);
    }

    [Fact]
    public async Task ZshPromptHookDoesNotBreakErrexit()
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/zsh")) return;
        var home = Path.Combine(_directory, "zsh-errexit-home");
        Directory.CreateDirectory(home);
        File.WriteAllText(Path.Combine(home, ".zshrc"), "setopt nounset errexit\n");
        var launch = Prepare("zsh");
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/zsh") { RedirectStandardOutput = true, WorkingDirectory = _directory };
        start.Environment["HOME"] = home;
        start.Environment["ZDOTDIR"] = launch.Environment["ZDOTDIR"]!;
        start.Environment["HITCH_USER_ZDOTDIR"] = home;
        start.Environment["HITCH_USER_ZDOTDIR_SET"] = "1";
        start.Environment["HITCH_SESSION"] = "7";
        start.Environment["HITCH_EXE"] = "/opt/hitch";
        start.ArgumentList.Add("-ic");
        start.ArgumentList.Add("false && true; print -r -- BEFORE; __hitch_install_prompt_hook; for __hitch_test_hook in $precmd_functions; do $__hitch_test_hook; done; print -r -- AFTER");
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("\u001b]7;exit:0\a", output, StringComparison.Ordinal);
        Assert.Contains("BEFORE", output, StringComparison.Ordinal);
        Assert.Contains("AFTER", output, StringComparison.Ordinal);
    }
}
