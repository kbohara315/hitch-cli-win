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
        Assert.Equal(1, output.Split("#7").Length - 1);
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
        File.WriteAllText(Path.Combine(home, ".zshrc"), $"setopt nounset errexit\nprint -r -- rc >> '{loaded}'\nfunction user_prompt {{ print -r -- \"$?\" > '{hook}' }}\nprecmd_functions+=(user_prompt)\n");
        var launch = Prepare("zsh");
        Assert.Equal(["-i"], launch.Arguments);
        Assert.Equal(Path.Combine(_directory, "zsh"), launch.Environment["ZDOTDIR"]);
        var start = new System.Diagnostics.ProcessStartInfo("/usr/bin/zsh") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = _directory };
        start.Environment["HOME"] = home;
        start.Environment["ZDOTDIR"] = launch.Environment["ZDOTDIR"]!;
        start.Environment["HITCH_USER_ZDOTDIR"] = home;
        start.Environment["HITCH_USER_ZDOTDIR_SET"] = "0";
        start.Environment["HISTFILE"] = Path.Combine(launch.Environment["ZDOTDIR"]!, ".zsh_history");
        start.Environment["HITCH_SESSION"] = "7";
        start.Environment["HITCH_EXE"] = "/opt/hitch";
        start.ArgumentList.Add("-ic");
        start.ArgumentList.Add("if (exit 7); then :; else user_prompt; if (exit 7); then :; else __hitch_precmd; fi; fi; if (true); then __hitch_precmd; fi; print -r -- \"ZDOT:${+ZDOTDIR}:${ZDOTDIR-unset} HIST:$HISTFILE CHILD:$(zsh -c 'print -r -- ${ZDOTDIR-unset}') VARS:$(zsh -c 'print -r -- ${+HITCH_USER_ZDOTDIR}:${+HITCH_USER_ZDOTDIR_SET}:${+__hitch_user_zdotdir}')\"");
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Equal(0, process.ExitCode);
        Assert.Contains("env", File.ReadAllText(loaded), StringComparison.Ordinal);
        Assert.Contains("rc", File.ReadAllText(loaded), StringComparison.Ordinal);
        Assert.Equal("7", File.ReadAllText(hook).Trim());
        Assert.Contains("\u001b]7;exit:7\a\u001b]7;file://localhost", output, StringComparison.Ordinal);
        Assert.Contains("\u001b]7;exit:0\a\u001b]7;file://localhost", output, StringComparison.Ordinal);
        Assert.Contains("ZDOT:0:unset", output, StringComparison.Ordinal);
        Assert.Contains("CHILD:unset", output, StringComparison.Ordinal);
        Assert.Contains("VARS:0:0:0", output, StringComparison.Ordinal);
        var history = System.Text.RegularExpressions.Regex.Match(output, @"HIST:(\S+)");
        Assert.True(history.Success, $"HISTFILE missing; output: {output}; stderr: {error}");
        Assert.False(history.Groups[1].Value.StartsWith(_directory, StringComparison.Ordinal));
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
}
