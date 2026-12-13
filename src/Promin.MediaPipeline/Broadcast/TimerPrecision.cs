using System.Runtime.InteropServices;

namespace Promin.MediaPipeline.Broadcast;

/// <summary>
/// Asks Windows to wake sleeping threads every millisecond instead of every 15.6 ms. The encoder's wait for a
/// picture, the broadcast's frame beat and the remote-control loop all sleep for less than one default step, and on
/// the default timer each such sleep runs on to the next 15.6 ms boundary. The request is the whole process's and
/// costs some power, so it is held only while video is being made.
/// </summary>
internal static class TimerPrecision
{
    private const uint OneMillisecond = 1;

    // processthreadsapi.h
    private const int ProcessPowerThrottling = 4;
    private const uint PowerThrottlingCurrentVersion = 1;
    private const uint PowerThrottlingIgnoreTimerResolution = 0x4;

    /// <summary>Starts a request for 1 ms wake-ups. Each call must be matched by one <see cref="Release"/>.</summary>
    public static void Raise()
    {
        // Windows 11 stops honouring the request while every window of the process is hidden, minimised or covered,
        // as the console's may be while its PC presents. State 0 for the flag opts out of that.
        var honourAlways = new PowerThrottlingState(PowerThrottlingCurrentVersion, PowerThrottlingIgnoreTimerResolution, 0);
        SetProcessInformation(GetCurrentProcess(), ProcessPowerThrottling, ref honourAlways, (uint)Marshal.SizeOf<PowerThrottlingState>());

        timeBeginPeriod(OneMillisecond);
    }

    /// <summary>Ends one request started by <see cref="Raise"/>.</summary>
    public static void Release() => timeEndPeriod(OneMillisecond);

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct PowerThrottlingState(uint Version, uint ControlMask, uint StateMask);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint milliseconds);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass, ref PowerThrottlingState information, uint size);
}
