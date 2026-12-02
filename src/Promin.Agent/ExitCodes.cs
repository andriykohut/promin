namespace Promin.Agent;

/// <summary>What the process exits with. Anything but <see cref="Success"/> is also said in the log or on the console.</summary>
internal static class ExitCodes
{
    public const int Success = 0;

    /// <summary>Something nobody planned for went wrong; the log has the exception.</summary>
    public const int Unexpected = 1;

    /// <summary>The command line, or the room code given on it, is not valid.</summary>
    public const int BadArguments = 2;

    /// <summary>QUIC is not available: this is not Windows 11.</summary>
    public const int QuicUnavailable = 3;

    /// <summary>The listener could not start: the port could not be bound, or this PC's own certificate cannot complete a handshake.</summary>
    public const int ListenerFailed = 4;

    /// <summary>
    /// A file the agent needs could not be read or written (identity, pinned console PCs, room code), or --install could
    /// not get a data folder that only SYSTEM and administrators made.
    /// </summary>
    public const int FileUnusable = 5;

    /// <summary>An --install or --uninstall was run without administrator rights.</summary>
    public const int NotElevated = 6;

    /// <summary>Registering, starting or removing the service or its firewall rule failed; the log or console has the detail.</summary>
    public const int ServiceControlFailed = 7;

    /// <summary>An update was accepted and saved in the update folder; the service checks it again and runs it.</summary>
    public const int UpdateReady = 8;
}
