using System.Diagnostics;
using System.Security.AccessControl;
using System.Security.Principal;
using Promin.Agent;

namespace Promin.Agent.Tests;

public class ServiceInstallTests
{
    private const string AgentExe = "C:\\p\\Promin.Agent.exe";

    // Whoever runs the tests owns the folders they make: the user, or Administrators when elevated, as on CI. The temp
    // folder grants the user, SYSTEM and Administrators, so the tests trust all of them, and the owner comes first, as
    // the owner of the folders the install creates, the part Administrators plays on an agent PC.
    private static readonly SecurityIdentifier[] Trusted =
    [
        .. new[]
        {
            OwnerOfANewFolder(),
            WindowsIdentity.GetCurrent().User!,
            new(WellKnownSidType.LocalSystemSid, null),
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
        }.Distinct(),
    ];

    private static ServiceInstall.Environment Fake(bool elevated, List<ExternalCommand> ran, Func<ExternalCommand, int>? result = null) =>
        new(() => elevated, cmd => { ran.Add(cmd); return result?.Invoke(cmd) ?? 0; }, Trusted);

    private static SecurityIdentifier OwnerOfANewFolder()
    {
        using var temp = new TempDirectory();
        return (SecurityIdentifier)new DirectoryInfo(temp.Path).GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier))!;
    }

    private static string DataFolder(TempDirectory temp) => Path.GetDirectoryName(temp.Paths.AgentDirectory)!;

    private static string[] MovedAside(TempDirectory temp) =>
        Directory.GetFileSystemEntries(Path.GetDirectoryName(DataFolder(temp))!, "Promin.untrusted-*");

    private static int Install(TempDirectory temp, ServiceInstall.Environment env, StringWriter? output = null) =>
        ServiceInstall.Run(install: true, env, temp.Paths, AgentExe, output ?? new StringWriter());

    /// <summary>Makes a junction (<c>/J</c>) or a hard link (<c>/H</c>) with cmd's mklink, which needs no privilege for either.</summary>
    private static void Mklink(string kind, string link, string target)
    {
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink {kind} \"{link}\" \"{target}\"")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    private static void SeedRoomCodeAndPairing(TempDirectory temp)
    {
        Directory.CreateDirectory(temp.Paths.AgentDirectory);
        File.WriteAllText(temp.Paths.RoomCodeFile, "{\"roomCode\":\"123456\"}");
        File.WriteAllText(temp.Paths.MastersFile, "[]");
    }

    [Fact]
    public void Install_KeepsADataFolderItTrusts()
    {
        using var temp = new TempDirectory();
        SeedRoomCodeAndPairing(temp);
        var output = new StringWriter();

        var code = Install(temp, Fake(elevated: true, []), output);

        Assert.Equal(ExitCodes.Success, code);
        Assert.Equal("{\"roomCode\":\"123456\"}", File.ReadAllText(temp.Paths.RoomCodeFile));
        Assert.True(File.Exists(temp.Paths.MastersFile));
        Assert.Empty(MovedAside(temp));
        Assert.DoesNotContain("untrusted", output.ToString());
    }

    [Fact]
    public void Install_MovesAsideADataFolderWithALinkInside_WithoutTouchingWhereItPoints()
    {
        using var temp = new TempDirectory();
        SeedRoomCodeAndPairing(temp);
        var elsewhere = temp.File("elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "keep.txt"), "keep");
        Mklink("/J", temp.Paths.UpdateDirectory, elsewhere);
        var output = new StringWriter();

        var code = Install(temp, Fake(elevated: true, []), output);

        Assert.Equal(ExitCodes.Success, code);
        var aside = Assert.Single(MovedAside(temp));
        Assert.True(File.Exists(Path.Combine(aside, "agent.json")));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(elsewhere, "keep.txt")));
        Assert.False(Directory.Exists(temp.Paths.UpdateDirectory));
        Assert.False(File.Exists(temp.Paths.RoomCodeFile));
        Assert.Contains(aside, output.ToString());
        Assert.Contains("room code", output.ToString());
    }

    [Fact]
    public void Install_MovesAsideADataFolderThatIsALink()
    {
        using var temp = new TempDirectory();
        var elsewhere = temp.File("elsewhere");
        Directory.CreateDirectory(elsewhere);
        File.WriteAllText(Path.Combine(elsewhere, "agent.json"), "theirs");
        Directory.CreateDirectory(Path.GetDirectoryName(DataFolder(temp))!);
        Mklink("/J", DataFolder(temp), elsewhere);

        var code = Install(temp, Fake(elevated: true, []));

        Assert.Equal(ExitCodes.Success, code);
        Assert.Single(MovedAside(temp));
        Assert.Equal("theirs", File.ReadAllText(Path.Combine(elsewhere, "agent.json")));
        Assert.False(File.GetAttributes(DataFolder(temp)).HasFlag(FileAttributes.ReparsePoint));
        Assert.False(File.Exists(temp.Paths.RoomCodeFile));
    }

    [Fact]
    public void Install_MovesAsideADataFolderThatIsAFile()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.GetDirectoryName(DataFolder(temp))!);
        File.WriteAllText(DataFolder(temp), "not a folder");

        var code = Install(temp, Fake(elevated: true, []));

        Assert.Equal(ExitCodes.Success, code);
        Assert.Equal("not a folder", File.ReadAllText(Assert.Single(MovedAside(temp))));
        Assert.True(Directory.Exists(temp.Paths.AgentDirectory));
    }

    [Fact]
    public void Install_MovesAsideADataFolderHoldingAFileWithTwoNames()
    {
        using var temp = new TempDirectory();
        SeedRoomCodeAndPairing(temp);
        var outside = temp.File("outside.json");
        File.WriteAllText(outside, "[]");
        File.Delete(temp.Paths.MastersFile);
        Mklink("/H", temp.Paths.MastersFile, outside);

        var code = Install(temp, Fake(elevated: true, []));

        Assert.Equal(ExitCodes.Success, code);
        Assert.Single(MovedAside(temp));
        Assert.True(File.Exists(outside));
        Assert.False(File.Exists(temp.Paths.MastersFile));
    }

    [Fact]
    public void Install_MovesAsideADataFolderWhereAFileGrantsSomeoneElseAccess()
    {
        using var temp = new TempDirectory();
        SeedRoomCodeAndPairing(temp);
        var roomCode = new FileInfo(temp.Paths.RoomCodeFile);
        var rules = roomCode.GetAccessControl();
        rules.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify, AccessControlType.Allow));
        roomCode.SetAccessControl(rules);

        var code = Install(temp, Fake(elevated: true, []));

        Assert.Equal(ExitCodes.Success, code);
        Assert.True(File.Exists(Path.Combine(Assert.Single(MovedAside(temp)), "agent.json")));
        Assert.False(File.Exists(temp.Paths.RoomCodeFile));
    }

    [Fact]
    public void Install_MovesAsideADataFolderThatGrantsSomeoneElseAccess()
    {
        using var temp = new TempDirectory();
        SeedRoomCodeAndPairing(temp);
        var folder = new DirectoryInfo(DataFolder(temp));
        var rules = folder.GetAccessControl();
        rules.AddAccessRule(new FileSystemAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        folder.SetAccessControl(rules);

        var code = Install(temp, Fake(elevated: true, []));

        Assert.Equal(ExitCodes.Success, code);
        Assert.Single(MovedAside(temp));
        Assert.False(File.Exists(temp.Paths.RoomCodeFile));
    }

    [Fact]
    public void Install_MakesItsFolders_OwnedByTheFirstTrustedAccount_AndOpenOnlyToTrustedAccounts()
    {
        using var temp = new TempDirectory();

        var code = Install(temp, Fake(elevated: true, []));

        Assert.Equal(ExitCodes.Success, code);
        foreach (var folder in new[] { DataFolder(temp), temp.Paths.AgentDirectory })
        {
            var security = new DirectoryInfo(folder).GetAccessControl();
            Assert.Equal(Trusted[0], security.GetOwner(typeof(SecurityIdentifier)));
            Assert.True(security.AreAccessRulesProtected); // nothing from %ProgramData%, which lets every user add files

            Assert.All(
                security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
                rule => Assert.Contains((SecurityIdentifier)rule.IdentityReference, Trusted));
        }
    }

    [Fact]
    public void Install_WhenTheDataFolderCannotBeMade_StopsBeforeTheService()
    {
        using var temp = new TempDirectory();
        File.WriteAllText(Path.GetDirectoryName(DataFolder(temp))!, "a file where its parent folder belongs");
        var ran = new List<ExternalCommand>();
        var output = new StringWriter();

        var code = Install(temp, Fake(elevated: true, ran), output);

        Assert.Equal(ExitCodes.FileUnusable, code);
        Assert.DoesNotContain(ran, c => c.FileName == "sc.exe");
        Assert.Contains(DataFolder(temp), output.ToString());
    }

    [Fact]
    public void Install_WithoutAdministrator_SaysSo_RunsNothing_AndReturnsNotElevated()
    {
        using var temp = new TempDirectory();
        var ran = new List<ExternalCommand>();
        var output = new StringWriter();

        var code = ServiceInstall.Run(install: true, Fake(elevated: false, ran), temp.Paths, AgentExe, output);

        Assert.Equal(ExitCodes.NotElevated, code);
        Assert.Empty(ran);
        Assert.Contains("administrator", output.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Install_RefusesWhenNotRunFromTheAgentExe()
    {
        using var temp = new TempDirectory();
        var ran = new List<ExternalCommand>();
        var output = new StringWriter();

        // Elevated, but the running exe is dotnet.exe (as under `dotnet run`): must refuse before touching anything.
        var code = ServiceInstall.Run(install: true, Fake(elevated: true, ran), temp.Paths, "C:\\p\\dotnet.exe", output);

        Assert.Equal(ExitCodes.BadArguments, code);
        Assert.Empty(ran);
        Assert.Contains("Promin.Agent.exe", output.ToString());
    }

    [Fact]
    public void Install_RegistersTheService_AddsTheFirewallRule_AndLocksTheDataFolder()
    {
        using var temp = new TempDirectory();
        var ran = new List<ExternalCommand>();

        var code = ServiceInstall.Run(install: true, Fake(elevated: true, ran), temp.Paths, AgentExe, new StringWriter());

        Assert.Equal(ExitCodes.Success, code);
        Assert.Contains(ran, c => c.FileName == "sc.exe" && c.Arguments.Contains("create") && c.Arguments.Contains("ProminAgent"));
        Assert.Contains(ran, c => c.FileName == "sc.exe" && c.Arguments.Contains("--service"));
        Assert.Contains(ran, c => c.FileName == "netsh.exe" && c.Arguments.Contains("17843"));
        Assert.Contains(ran, c => c.FileName == "icacls.exe" && c.Arguments.StartsWith($"\"{DataFolder(temp)}\" "));
        Assert.True(Directory.Exists(temp.Paths.AgentDirectory));
        Assert.Empty(MovedAside(temp));
    }

    [Fact]
    public void Install_IsIdempotent_UpdatesBinPath_AndTreatsRunningServiceAsSuccess()
    {
        using var temp = new TempDirectory();
        var ran = new List<ExternalCommand>();
        // sc create → 1073 (already exists); sc start → 1056 (already running). Install must still succeed.
        var env = Fake(elevated: true, ran, cmd =>
            cmd.Arguments.Contains("create") ? 1073 :
            cmd.Arguments.StartsWith("start ") ? 1056 : 0);

        var code = ServiceInstall.Run(install: true, env, temp.Paths, AgentExe, new StringWriter());

        Assert.Equal(ExitCodes.Success, code);
        // On the already-exists path it reconfigures the binPath rather than leaving a stale one.
        Assert.Contains(ran, c => c.FileName == "sc.exe" && c.Arguments.StartsWith("config ") && c.Arguments.Contains("ProminAgent"));
    }

    [Fact]
    public void Install_WhenARequiredStepFails_ReturnsServiceControlFailed_AndSkipsLaterSteps()
    {
        using var temp = new TempDirectory();
        var ran = new List<ExternalCommand>();
        // The firewall rule fails; the service must not then be started.
        var env = Fake(elevated: true, ran, cmd =>
            cmd.FileName == "netsh.exe" && cmd.Arguments.Contains("add") ? 1 : 0);

        var code = ServiceInstall.Run(install: true, env, temp.Paths, AgentExe, new StringWriter());

        Assert.Equal(ExitCodes.ServiceControlFailed, code);
        Assert.DoesNotContain(ran, c => c.FileName == "sc.exe" && c.Arguments.StartsWith("start "));
    }

    [Fact]
    public void Uninstall_StopsAndDeletesTheService_AndRemovesTheFirewallRule_LeavingDataFiles()
    {
        using var temp = new TempDirectory();
        var ran = new List<ExternalCommand>();
        var output = new StringWriter();

        var code = ServiceInstall.Run(install: false, Fake(elevated: true, ran), temp.Paths, AgentExe, output);

        Assert.Equal(ExitCodes.Success, code);
        Assert.Contains(ran, c => c.FileName == "sc.exe" && c.Arguments.Contains("delete"));
        Assert.Contains(ran, c => c.FileName == "netsh.exe" && c.Arguments.Contains("delete"));
        Assert.Contains(temp.Paths.AgentDirectory, output.ToString()); // tells the user where the data was left
    }

    [Fact]
    public void Uninstall_WhenServiceDoesNotExist_IsStillSuccess()
    {
        using var temp = new TempDirectory();
        var ran = new List<ExternalCommand>();
        // sc delete → 1060 (service does not exist): uninstall is idempotent.
        var env = Fake(elevated: true, ran, cmd => cmd.Arguments.StartsWith("delete ") ? 1060 : 0);

        var code = ServiceInstall.Run(install: false, env, temp.Paths, AgentExe, new StringWriter());

        Assert.Equal(ExitCodes.Success, code);
    }

    [Fact]
    public void CommandStrings_CarryTheExactSecurityRelevantArguments()
    {
        var register = ServiceInstall.Commands.Register(AgentExe);
        Assert.Equal("sc.exe", register.FileName);
        Assert.Contains("binPath= \"\\\"", register.Arguments);
        Assert.Contains("start= auto", register.Arguments);
        Assert.Contains("obj= LocalSystem", register.Arguments);

        var firewall = ServiceInstall.Commands.AddFirewall(AgentExe);
        Assert.Equal("netsh.exe", firewall.FileName);
        Assert.Contains("dir=in", firewall.Arguments);
        Assert.Contains("protocol=UDP", firewall.Arguments);
        Assert.Contains("localport=17843", firewall.Arguments);
        Assert.Contains("program=", firewall.Arguments);

        var lockFolder = ServiceInstall.Commands.LockFolder("C:\\ProgramData\\Promin");
        Assert.Equal("icacls.exe", lockFolder.FileName);
        Assert.Contains("/inheritance:r", lockFolder.Arguments);
        Assert.Contains("/grant:r", lockFolder.Arguments);
        Assert.Contains("*S-1-5-18", lockFolder.Arguments);
        Assert.Contains("*S-1-5-32-544", lockFolder.Arguments);
        Assert.EndsWith(" /L", lockFolder.Arguments); // a link at the folder's path is locked itself, never what it points to
    }
}
