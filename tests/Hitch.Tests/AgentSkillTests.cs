using Hitch;
using Xunit;

namespace Hitch.Tests;

public sealed class AgentSkillTests
{
    [Fact]
    public void HitchSkillOutputMatchesTheRepositorySource()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "CONTEXT.md")))
            directory = directory.Parent;

        Assert.NotNull(directory);
        var source = File.ReadAllText(Path.Combine(directory!.FullName, "SKILL.md"));

        Assert.Equal(source, Program.GetAgentInstructions());
        Assert.Contains("name: hitch", source, StringComparison.Ordinal);
        Assert.Contains("hitch send-keys", source, StringComparison.Ordinal);
    }

    [Fact]
    public void InstallSkillWritesBothFoldersAndBacksUpWhatItReplaces()
    {
        var home = Directory.CreateTempSubdirectory("hitch-skill-").FullName;
        try
        {
            var installer = new Setup.ShellIntegrationInstaller(Path.Combine(home, "app"), home);
            var backups = Path.Combine(home, "app", "backups");
            var paths = installer.InstallSkill("old", home);
            Assert.Equal([Path.Combine(home, ".claude", "skills", "hitch", "SKILL.md"),
                Path.Combine(home, ".agents", "skills", "hitch", "SKILL.md")], paths);

            installer.InstallSkill("old", home); // unchanged: nothing to back up
            Assert.False(Directory.Exists(backups));

            installer.InstallSkill("new", home);
            Assert.All(paths, path => Assert.Equal("new", File.ReadAllText(path)));
            Assert.Equal(["old", "old"], Directory.GetFiles(backups).Select(File.ReadAllText));
        }
        finally { Directory.Delete(home, recursive: true); }
    }
}
