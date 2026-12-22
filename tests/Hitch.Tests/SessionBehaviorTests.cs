using System.Text;
using Hitch.Sessions;
using Xunit;

namespace Hitch.Tests;

public sealed class SessionBehaviorTests
{
    [Theory]
    [InlineData(new string[0], "Start", null, null)]
    [InlineData(new[] { "START", "--shell", "pwsh.exe" }, "Start", "pwsh.exe", "START")]
    [InlineData(new[] { "on", "--shell", "cmd.exe" }, "Start", "cmd.exe", "on")]
    [InlineData(new[] { "--help" }, "Help", null, "--help")]
    [InlineData(new[] { "status", "12" }, "Status", null, "status")]
    public void ProgramOwnsTopLevelAliasesAndStartOptions(string[] args, string kind, string? shell, string? command)
    {
        var parsed = Program.Parse(args);

        Assert.Equal(kind, parsed.Kind.ToString());
        Assert.Equal(shell, parsed.ShellPath);
        Assert.Equal(command, parsed.Command);
        Assert.Equal(args.Skip(1), parsed.Arguments);
    }

    [Fact]
    public void EncodesNamedKeysAndPreservesTextSpaces()
    {
        var bytes = KeyEncoder.Encode(["Write-Output hello", "Enter"]);

        Assert.Equal("Write-Output hello\r", Encoding.UTF8.GetString(bytes));
        Assert.Equal("echo one two", Encoding.UTF8.GetString(KeyEncoder.Encode(["echo", "one", "two"])));
    }

    [Fact]
    public void AllowsControlKeysButRecognizesOrdinaryTextAsInput()
    {
        Assert.True(KeyEncoder.IsControlOnly(["C-c", "C-l"]));
        Assert.True(KeyEncoder.StartsWithInterrupt(["C-c", "Enter"]));
        Assert.False(KeyEncoder.IsControlOnly(["C-c", "hello"]));
    }
}
