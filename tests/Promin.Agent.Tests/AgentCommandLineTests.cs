namespace Promin.Agent.Tests;

public class AgentCommandLineTests
{
    [Fact]
    public void NoArguments_RunTheAgent_FullScreen()
    {
        var command = AgentCommandLine.Parse([]);

        Assert.Equal(AgentMode.Run, command.Mode);
        Assert.False(command.Windowed);
    }

    [Fact]
    public void Windowed_RunsTheAgent_InAWindow()
    {
        var command = AgentCommandLine.Parse(["--windowed"]);

        Assert.Equal(AgentMode.Run, command.Mode);
        Assert.True(command.Windowed);
    }

    [Fact]
    public void SetRoomCode_CarriesTheArgumentAsTyped()
    {
        var command = AgentCommandLine.Parse(["--set-room-code", "482 913"]);

        Assert.Equal(AgentMode.SetRoomCode, command.Mode);
        Assert.Equal("482 913", command.RoomCode);
    }

    [Fact]
    public void ResetPairing_IsRecognised()
    {
        Assert.Equal(AgentMode.ResetPairing, AgentCommandLine.Parse(["--reset-pairing"]).Mode);
    }

    [Fact]
    public void TheOptionsDoNotCareAboutCase()
    {
        Assert.True(AgentCommandLine.Parse(["--WINDOWED"]).Windowed);
        Assert.Equal(AgentMode.ResetPairing, AgentCommandLine.Parse(["--Reset-Pairing"]).Mode);
    }

    [Theory]
    [InlineData("--install", AgentMode.Install)]
    [InlineData("--uninstall", AgentMode.Uninstall)]
    [InlineData("--service", AgentMode.Service)]
    public void TheServiceCommands_AreRecognised(string arg, object expected) // object: AgentMode is internal, a public test can't take it
    {
        Assert.Equal(expected, (object)AgentCommandLine.Parse([arg]).Mode);
    }

    [Fact]
    public void TheServiceCommands_DoNotCareAboutCase()
    {
        Assert.Equal(AgentMode.Install, AgentCommandLine.Parse(["--INSTALL"]).Mode);
    }

    [Theory]
    [InlineData("--install", "extra")]
    [InlineData("--service", "--windowed")]
    public void TheServiceCommands_TakeNoExtraArgument(params string[] args)
    {
        Assert.Equal(AgentMode.Invalid, AgentCommandLine.Parse(args).Mode);
    }

    [Fact]
    public void Received_ParsesCountFolderAndPaths()
    {
        var command = AgentCommandLine.Parse(
            ["--received", "2", @"C:\Users\p\Desktop\Promin", @"C:\Users\p\Desktop\Promin\quiz.html"]);

        Assert.Equal(AgentMode.Received, command.Mode);
        Assert.Equal(2, command.ReceivedCount);
        Assert.Equal(@"C:\Users\p\Desktop\Promin", command.ProminFolder);
        Assert.Equal([@"C:\Users\p\Desktop\Promin\quiz.html"], command.OpenPaths);
    }

    [Fact]
    public void Received_WithNoPathsToOpen_IsValid()
    {
        var command = AgentCommandLine.Parse(["--RECEIVED", "1", @"C:\x"]);

        Assert.Equal(AgentMode.Received, command.Mode);
        Assert.Empty(command.OpenPaths!);
    }

    [Theory]
    [InlineData("--received", "0", @"C:\x")]
    [InlineData("--received", "x", @"C:\x")]
    [InlineData("--received", "1")]
    public void Received_WithACountBelowOne_OrNoFolder_IsInvalid(params string[] args)
    {
        var command = AgentCommandLine.Parse(args);

        Assert.Equal(AgentMode.Invalid, command.Mode);
        Assert.False(string.IsNullOrWhiteSpace(command.Problem));
    }

    [Fact]
    public void Website_ParsesTheAddress()
    {
        var command = AgentCommandLine.Parse(["--website", "https://forms.gle/abc"]);

        Assert.Equal(AgentMode.Website, command.Mode);
        Assert.Equal("https://forms.gle/abc", command.Address);
    }

    [Theory]
    [InlineData("--website")]
    [InlineData("--website", "https://a.example", "https://b.example")]
    public void Website_TakesExactlyOneAddress(params string[] args) =>
        Assert.Equal(AgentMode.Invalid, AgentCommandLine.Parse(args).Mode);

    [Fact]
    public void HelperCheck_Parses()
    {
        Assert.Equal(AgentMode.HelperCheck, AgentCommandLine.Parse(["--helper-check"]).Mode);
    }

    [Theory]
    [InlineData("--set-room-code")]
    [InlineData("--set-room-code", "123456", "extra")]
    [InlineData("--reset-pairing", "--windowed")]
    [InlineData("--windowed", "--set-room-code", "123456")]
    [InlineData("--window")]
    [InlineData("482913")]
    public void AnythingElse_IsInvalid_AndSaysSo(params string[] args)
    {
        var command = AgentCommandLine.Parse(args);

        Assert.Equal(AgentMode.Invalid, command.Mode);
        Assert.False(string.IsNullOrWhiteSpace(command.Problem));
    }
}
