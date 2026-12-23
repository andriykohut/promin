using System.Runtime.InteropServices;
using Promin.MediaPipeline.Capture;

namespace Promin.MediaPipeline.Tests.Capture;

// The lock screen's desktop needs SYSTEM, so a desktop made here stands in for "not the one that receives input".
public class InputDesktopTests
{
    private const uint GENERIC_ALL = 0x10000000;
    private const int UOI_NAME = 2;

    [Fact]
    public void AThreadElsewhere_IsOnTheInputDesktopWhileJoined_AndBackOnItsOwnAfterwards()
    {
        Assert.SkipUnless(InputDesktop.CanJoin(), "This session has no desktop that receives input.");

        var elsewhere = $"promin-test-{Guid.NewGuid():N}";
        var seen = new List<string>();
        var thread = new Thread(() =>
        {
            var desktop = CreateDesktopW(elsewhere, 0, 0, 0, GENERIC_ALL, 0);
            SetThreadDesktop(desktop);
            seen.Add(CurrentDesktop());
            using (InputDesktop.Join())
            {
                seen.Add(CurrentDesktop());
            }

            seen.Add(CurrentDesktop());
        });
        thread.Start();
        thread.Join();

        Assert.Equal([elsewhere, "Default", elsewhere], seen);
    }

    private static string CurrentDesktop()
    {
        var name = new char[256];
        GetUserObjectInformationW(GetThreadDesktop(GetCurrentThreadId()), UOI_NAME, name, (uint)name.Length * sizeof(char), out _);
        return new string(name).TrimEnd('\0');
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint threadId);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadDesktop(nint desktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateDesktopW(string name, nint device, nint mode, uint flags, uint access, nint security);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(nint handle, int index, [Out] char[] buffer, uint length, out uint needed);
}
