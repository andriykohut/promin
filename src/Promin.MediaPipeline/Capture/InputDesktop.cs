using System.Runtime.InteropServices;

namespace Promin.MediaPipeline.Capture;

/// <summary>
/// A thread's stay on the desktop that receives input right now, from <see cref="Join"/> to <see cref="Dispose"/>.
/// Windows keeps the lock screen's password page and admin prompts on a desktop of their own, and lets a thread
/// capture a desktop or send input to it only while the thread is on it.
/// </summary>
public readonly ref struct InputDesktop
{
    private const uint MAXIMUM_ALLOWED = 0x02000000;

    private readonly nint _own;
    private readonly nint _joined;

    private InputDesktop(nint own, nint joined) => (_own, _joined) = (own, joined);

    /// <summary>
    /// Puts the calling thread on the desktop that receives input. The thread stays where it is, and nothing is thrown,
    /// when Windows refuses: only SYSTEM may join the desktop of the lock screen and admin prompts, and a thread that
    /// owns a window or a hook cannot move. Dispose it on the same thread.
    /// </summary>
    public static InputDesktop Join()
    {
        var own = GetThreadDesktop(GetCurrentThreadId());
        var joined = OpenInputDesktop(0, false, MAXIMUM_ALLOWED);
        if (joined != 0 && !SetThreadDesktop(joined))
        {
            CloseDesktop(joined);
            joined = 0;
        }

        return new InputDesktop(own, joined);
    }

    /// <summary>Whether Windows lets this process open the desktop that receives input right now.</summary>
    public static bool CanJoin()
    {
        var desktop = OpenInputDesktop(0, false, MAXIMUM_ALLOWED);
        return desktop != 0 && CloseDesktop(desktop);
    }

    /// <summary>Puts the thread back on the desktop it came from.</summary>
    public void Dispose()
    {
        if (_joined != 0)
        {
            SetThreadDesktop(_own);
            CloseDesktop(_joined);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    private static extern nint GetThreadDesktop(uint threadId);

    [DllImport("user32.dll")]
    private static extern nint OpenInputDesktop(uint flags, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint access);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetThreadDesktop(nint desktop);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseDesktop(nint desktop);
}
