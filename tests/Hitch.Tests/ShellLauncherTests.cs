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
        start.ArgumentList.Add("__hitch_prompt; __hitch_prompt; printf '%s' \"$PS1\"");
        using var process = System.Diagnostics.Process.Start(start)!;
        var output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.Contains("\u001b]7;file://localhost" + (weird.StartsWith("/var/", StringComparison.Ordinal) && OperatingSystem.IsMacOS() ? "/private" : "") + weird.Replace("%", "%25") + "\a", output, StringComparison.Ordinal);
        Assert.Equal(1, output.Split("#7").Length - 1);
    }
}
