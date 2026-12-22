using Hitch.Setup;
using Xunit;

namespace Hitch.Tests;

public sealed class ShellIntegrationInstallerTests
{
    [WindowsFact]
    public async Task NonInteractiveInstallIsRepeatableWithoutTouchingUserProfileOrPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "hitch-tests-" + Guid.NewGuid().ToString("N"));
        var documents = Path.Combine(root, "documents");
        var sourceExecutable = Path.Combine(root, "source.exe");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(sourceExecutable, "test executable");
        var addedPathDirectories = new List<string>();
        var installer = new ShellIntegrationInstaller(
            Path.Combine(root, "install"), documents, addedPathDirectories.Add, () => { });

        try
        {
            Assert.True(await installer.InstallNonInteractiveAsync(sourceExecutable));
            var profile = Path.Combine(documents, "PowerShell", "Microsoft.PowerShell_profile.ps1");
            var wrapper = Path.Combine(root, "install", "bin", "hitch.cmd");
            var installedExecutable = Path.Combine(root, "install", "app", "hitch.exe");
            var firstProfile = await File.ReadAllTextAsync(profile);
            var firstWrapper = await File.ReadAllTextAsync(wrapper);
            var profileWrite = File.GetLastWriteTimeUtc(profile);
            var wrapperWrite = File.GetLastWriteTimeUtc(wrapper);
            var executableWrite = File.GetLastWriteTimeUtc(installedExecutable);
            var backupDirectory = Path.Combine(root, "install", "backups");
            var backupsBeforeRerun = Directory.Exists(backupDirectory) ? Directory.GetFiles(backupDirectory).Length : 0;
            Assert.True(await installer.InstallNonInteractiveAsync(sourceExecutable));

            Assert.Equal(firstProfile, await File.ReadAllTextAsync(profile));
            Assert.Equal(firstWrapper, await File.ReadAllTextAsync(wrapper));
            Assert.Equal(profileWrite, File.GetLastWriteTimeUtc(profile));
            Assert.Equal(wrapperWrite, File.GetLastWriteTimeUtc(wrapper));
            Assert.Equal(executableWrite, File.GetLastWriteTimeUtc(installedExecutable));
            Assert.Equal(backupsBeforeRerun, Directory.Exists(backupDirectory) ? Directory.GetFiles(backupDirectory).Length : 0);
            Assert.Single(addedPathDirectories);
            Assert.All(addedPathDirectories, path => Assert.EndsWith(Path.Combine("install", "bin"), path));
            Assert.True(File.Exists(Path.Combine(documents, "WindowsPowerShell", "Microsoft.PowerShell_profile.ps1")));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [WindowsFact]
    public async Task InstallBroadcastsEnvironmentChangeAfterUpdatingUserPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "hitch-installer-test-" + Guid.NewGuid().ToString("N"));
        var documents = Path.Combine(root, "documents");
        var executable = Path.Combine(root, "hitch.exe");
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(executable, "test executable");
        var events = new List<string>();
        var installer = new ShellIntegrationInstaller(
            Path.Combine(root, "install"),
            documents,
            path => events.Add($"path:{path}"),
            () => events.Add("environment-changed"));
        var originalInput = Console.In;

        try
        {
            Console.SetIn(new StringReader("yes" + Environment.NewLine));
            Assert.True(await installer.InstallAsync(executable));
            Assert.Equal(2, events.Count);
            Assert.StartsWith("path:", events[0], StringComparison.Ordinal);
            Assert.Equal("environment-changed", events[1]);
        }
        finally
        {
            Console.SetIn(originalInput);
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private const string OriginalBlock = "# >>> hitch shell integration >>>\nsource ~/.original-hitch\n# <<< hitch shell integration <<<";

    [Fact]
    public async Task UnixInstallAddsItsOwnBlockAfterTheOriginalsAndIsIdempotent()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "hitch setup test-" + Guid.NewGuid().ToString("N"));
        var home = Path.Combine(root, "home with spaces");
        var install = Path.Combine(root, "install");
        var bashrc = Path.Combine(home, ".bashrc");
        var command = Path.Combine(home, ".local", "bin", "hitch");
        var source = Path.Combine(root, "hitch source");
        Directory.CreateDirectory(Path.GetDirectoryName(command)!);
        Directory.CreateDirectory(Path.Combine(install, "app"));
        await File.WriteAllTextAsync(Path.Combine(install, "app", "hitch-pty"), "old helper");
        await File.WriteAllTextAsync(bashrc, "# user\n" + OriginalBlock + "\n");
        await File.WriteAllTextAsync(command, "user command\n");
        await File.WriteAllTextAsync(source, "#!/bin/sh\nexit 0\n");
        var installer = new ShellIntegrationInstaller(install, home, loginShell: "/bin/bash");
        try
        {
            Assert.True(await installer.InstallNonInteractiveAsync(source));
            var text = await File.ReadAllTextAsync(bashrc);
            Assert.StartsWith("# user\n" + OriginalBlock, text, StringComparison.Ordinal);
            Assert.True(text.IndexOf("# >>> hitch-cli-win shell integration >>>", StringComparison.Ordinal) > text.IndexOf("<<< hitch shell integration <<<", StringComparison.Ordinal));
            Assert.Contains("HITCH_CWD_SYNC_FILE", text, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(install, "app", "hitch-pty")));
            Assert.False(File.Exists(Path.Combine(home, ".zshrc")));
            Assert.Equal(Path.GetFullPath(Path.Combine(install, "app", "hitch")), new FileInfo(command).LinkTarget);
            var backups = Directory.GetFiles(Path.Combine(install, "backups"));
            Assert.Contains(backups, path => Path.GetFileName(path).StartsWith("home with spaces-.bashrc.", StringComparison.Ordinal));
            Assert.Contains(backups, path => Path.GetFileName(path).StartsWith("bin-hitch.", StringComparison.Ordinal));

            Assert.True(await installer.InstallNonInteractiveAsync(source));
            Assert.Equal(text, await File.ReadAllTextAsync(bashrc));
            Assert.Equal(backups.Length, Directory.GetFiles(Path.Combine(install, "backups")).Length);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public async Task UnixInstallReplacesOnlyItsOwnOldMarkerBlockAndConfiguresZshOnlyForZshUsers()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "hitch setup test-" + Guid.NewGuid().ToString("N"));
        var home = Path.Combine(root, "home");
        var source = Path.Combine(root, "hitch");
        Directory.CreateDirectory(home);
        await File.WriteAllTextAsync(source, "#!/bin/sh\n");
        const string own = "# >>> hitch shell integration >>>\n'/h/.local/share/hitch/app/hitch' on\n# <<< hitch shell integration <<<";
        await File.WriteAllTextAsync(Path.Combine(home, ".bashrc"), own + "\n");
        try
        {
            await new ShellIntegrationInstaller(Path.Combine(root, "i1"), home, loginShell: "/bin/bash").InstallNonInteractiveAsync(source);
            var bashrc = await File.ReadAllTextAsync(Path.Combine(home, ".bashrc"));
            Assert.DoesNotContain("# >>> hitch shell integration >>>", bashrc, StringComparison.Ordinal);
            Assert.Contains("# >>> hitch-cli-win shell integration >>>", bashrc, StringComparison.Ordinal);
            Assert.False(File.Exists(Path.Combine(home, ".zshrc")));

            await new ShellIntegrationInstaller(Path.Combine(root, "i2"), home, loginShell: "/usr/bin/zsh").InstallNonInteractiveAsync(source);
            Assert.Contains("# >>> hitch-cli-win shell integration >>>", await File.ReadAllTextAsync(Path.Combine(home, ".zshrc")), StringComparison.Ordinal);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("bash")]
    [InlineData("zsh")]
    public async Task UnixBlockParsesInBothShells(string shell)
    {
        if (OperatingSystem.IsWindows() || !File.Exists("/usr/bin/" + shell) && !File.Exists("/bin/" + shell)) return;
        var root = Path.Combine(Path.GetTempPath(), "hitch setup test-" + Guid.NewGuid().ToString("N"));
        var home = Path.Combine(root, "home");
        Directory.CreateDirectory(home);
        await File.WriteAllTextAsync(Path.Combine(root, "hitch"), "#!/bin/sh\n");
        try
        {
            await new ShellIntegrationInstaller(Path.Combine(root, "i"), home, loginShell: "/bin/zsh").InstallNonInteractiveAsync(Path.Combine(root, "hitch"));
            var start = new System.Diagnostics.ProcessStartInfo(shell) { RedirectStandardError = true };
            start.ArgumentList.Add("-n");
            start.ArgumentList.Add(Path.Combine(home, shell == "zsh" ? ".zshrc" : ".bashrc"));
            using var process = System.Diagnostics.Process.Start(start)!;
            var error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, error);
        }
        finally { Directory.Delete(root, recursive: true); }
    }
}
