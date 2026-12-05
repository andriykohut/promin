using System.Diagnostics;
using Promin.Master.Core.Control;
using Promin.Master.Core.Rooms;
using Promin.Master.Core.Updates;
using Promin.Protocol.Messages;
using Promin.Protocol.Updates;

namespace Promin.Master.Core.Wall;

/// <summary>One connection to one agent PC, as <see cref="RoomConnections{TConnection}"/> holds it.</summary>
public interface IPcConnection : IAsyncDisposable
{
    /// <summary>The next screen picture: JPEG bytes, or empty when the PC's screen is not available. Throws once the connection has ended.</summary>
    ValueTask<byte[]> ReceivePictureAsync(CancellationToken ct);

    /// <summary>
    /// The next <see cref="LockState"/>, <see cref="PowerState"/> or <see cref="WebsiteState"/> the PC sends on the lock stream. Opens the lock stream on
    /// first use. Throws once the stream or the connection has ended.
    /// </summary>
    Task<ControlMessage> ReceiveLockStreamAsync(CancellationToken ct);

    /// <summary>Asks the PC to lock, showing <paramref name="message"/>. Opens the lock stream on first use.</summary>
    Task SendLockAsync(string message, CancellationToken ct);

    /// <summary>Asks the PC to unlock. Opens the lock stream on first use.</summary>
    Task SendUnlockAsync(CancellationToken ct);

    /// <summary>Orders the PC to shut down or restart. Opens the lock stream on first use.</summary>
    Task SendPowerAsync(PowerAction action, CancellationToken ct);

    /// <summary>Orders the PC to open <paramref name="address"/> in its browser. Opens the lock stream on first use.</summary>
    Task SendOpenWebsiteAsync(string address, CancellationToken ct);

    /// <summary>
    /// Opens a remote stream and starts viewing the PC; <see cref="TakeControl"/> on the session asks for control. Throws
    /// <see cref="ControlRefusedException"/> when the PC refuses and <see cref="TimeoutException"/> when it does not
    /// answer within 10 seconds.
    /// </summary>
    Task<IControlSession> StartViewingAsync(CancellationToken ct);

    /// <summary>
    /// Opens the update stream and returns the agent's version; null when the version it gives does not read. Asked once,
    /// right after connecting. Throws once the stream or the connection has ended.
    /// </summary>
    Task<ReleaseVersion?> AskVersionAsync(CancellationToken ct);

    /// <summary>Offers <paramref name="file"/> on the update stream and returns the agent's answer. Throws once the stream or the connection has ended.</summary>
    Task<UpdateOutcome> SendUpdateAsync(UpdateFile file, CancellationToken ct);
}

/// <summary>What the wall uses of the room connections.</summary>
public interface IRoomConnections
{
    /// <summary>Raised on any thread with a PC's id and its newest picture (empty: screen not available).</summary>
    event Action<string, byte[]>? PictureArrived;

    /// <summary>Raised on any thread when a PC's connection has ended or been dropped.</summary>
    event Action<string>? Ended;

    /// <summary>Raised on any thread with a PC's id and whether it reports itself locked: after it connects, after each lock or unlock it was sent, and when a lock comes back by itself.</summary>
    event Action<string, bool>? LockReported;

    /// <summary>Raised on any thread with a PC's id and its answer to <see cref="Power"/>: true when Windows took the order.</summary>
    event Action<string, bool>? PowerAnswered;

    /// <summary>Raised on any thread with a PC's id and its answer to <see cref="OpenWebsite"/>: true when Windows took the address.</summary>
    event Action<string, bool>? WebsiteAnswered;

    /// <summary>Raised on any thread with a PC's id and the version its agent reported, once per connection, right after it connected.</summary>
    event Action<string, ReleaseVersion>? VersionReported;

    /// <summary>The PC is online at this address: dial it, unless it is connected, being dialled, or was tried less than five seconds ago.</summary>
    void Want(RoomMember pc);

    /// <summary>Closes the PC's connection, if any. The next <see cref="Want"/> dials again at once.</summary>
    void Drop(string deviceId);

    /// <summary>Asks the PC to lock, showing <paramref name="message"/>. Does nothing when the PC has no open connection, and never throws; the PC's report is the answer.</summary>
    void Lock(string deviceId, string message);

    /// <summary>Asks the PC to unlock. Completes without effect when the PC has no open connection, and never throws.</summary>
    Task UnlockAsync(string deviceId);

    /// <summary>Orders the PC to shut down or restart. Does nothing when the PC has no open connection, and never throws; the answer is <see cref="PowerAnswered"/>.</summary>
    void Power(string deviceId, PowerAction action);

    /// <summary>Orders the PC to open a web address in its browser. Does nothing when the PC has no open connection, and never throws; the answer is <see cref="WebsiteAnswered"/>.</summary>
    void OpenWebsite(string deviceId, string address);

    /// <summary>Starts viewing the PC. Null when the PC has no open connection, refuses, or does not answer; never throws.</summary>
    Task<IControlSession?> StartViewingAsync(string deviceId);

    /// <summary>Offers the PC an agent setup. Null when it has no open connection or the connection ended before it answered; never throws.</summary>
    Task<UpdateOutcome?> UpdateAsync(string deviceId, UpdateFile file);
}

/// <summary>
/// One standing connection to each online agent PC: dialled when the wall says the PC is online, kept until it
/// ends, is dropped, or the console closes. The PCs' screen pictures arrive on it, and the broadcast runs over it
/// (<see cref="GetAsync"/>) instead of dialling.
/// </summary>
/// <remarks>
/// A failed dial is reported (for the log) once, until the PC has been reached again: a PC that refuses this
/// console is tried every five seconds for as long as it announces itself, and the log is not capped.
/// </remarks>
public sealed class RoomConnections<TConnection> : IRoomConnections, IAsyncDisposable
    where TConnection : class, IPcConnection
{
    public static readonly TimeSpan DialGap = TimeSpan.FromSeconds(5);

    // Closing a connection to a PC that has gone silent lasts until QUIC gives up on it; nothing waits that long.
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(1);

    private readonly Func<RoomMember, CancellationToken, Task<TConnection>> _dial;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<string, Exception> _dialFailed;
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private bool _closed;

    public RoomConnections(
        Func<RoomMember, CancellationToken, Task<TConnection>> dial, Func<DateTimeOffset> now, Action<string, Exception> dialFailed)
    {
        ArgumentNullException.ThrowIfNull(dial);
        ArgumentNullException.ThrowIfNull(now);
        ArgumentNullException.ThrowIfNull(dialFailed);
        _dial = dial;
        _now = now;
        _dialFailed = dialFailed;
    }

    public event Action<string, byte[]>? PictureArrived;

    public event Action<string>? Ended;

    public event Action<string, bool>? LockReported;

    public event Action<string, bool>? PowerAnswered;

    public event Action<string, bool>? WebsiteAnswered;

    public event Action<string, ReleaseVersion>? VersionReported;

    public void Want(RoomMember pc)
    {
        ArgumentNullException.ThrowIfNull(pc);
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            if (_entries.TryGetValue(pc.DeviceId, out var entry)
                && (entry.Connection is not null || entry.Dialling is not null || _now() - entry.TriedAt < DialGap))
            {
                return;
            }

            StartDial(pc, entry);
        }
    }

    /// <summary>
    /// For the broadcast: the PC's open connection, the dial already in progress, or a dial started now whatever the
    /// gap. Null when it cannot be reached.
    /// </summary>
    public async Task<TConnection?> GetAsync(RoomMember pc, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pc);
        Task<TConnection?> pending;
        lock (_gate)
        {
            if (_closed)
            {
                return null;
            }

            _entries.TryGetValue(pc.DeviceId, out var entry);
            if (entry?.Connection is { } open)
            {
                return open;
            }

            pending = entry?.Dialling ?? StartDial(pc, entry);
        }

        return await pending.WaitAsync(ct).ConfigureAwait(false);
    }

    public void Drop(string deviceId)
    {
        Entry? entry;
        lock (_gate)
        {
            _entries.Remove(deviceId, out entry);
        }

        if (entry is null)
        {
            return;
        }

        entry.Cts.Cancel();
        if (entry.Connection is { } connection)
        {
            _ = CloseAsync(connection);
        }

        Ended?.Invoke(deviceId);
    }

    public void Lock(string deviceId, string message) =>
        _ = SendAsync(deviceId, (connection, ct) => connection.SendLockAsync(message, ct));

    public Task UnlockAsync(string deviceId) =>
        SendAsync(deviceId, (connection, ct) => connection.SendUnlockAsync(ct));

    public void Power(string deviceId, PowerAction action) =>
        _ = SendAsync(deviceId, (connection, ct) => connection.SendPowerAsync(action, ct));

    public void OpenWebsite(string deviceId, string address) =>
        _ = SendAsync(deviceId, (connection, ct) => connection.SendOpenWebsiteAsync(address, ct));

    public async Task<IControlSession?> StartViewingAsync(string deviceId)
    {
        IControlSession? session = null;
        await SendAsync(deviceId, async (connection, ct) => session = await connection.StartViewingAsync(ct).ConfigureAwait(false)).ConfigureAwait(false);
        return session;
    }

    public async Task<UpdateOutcome?> UpdateAsync(string deviceId, UpdateFile file)
    {
        UpdateOutcome? outcome = null;
        await SendAsync(deviceId, async (connection, ct) => outcome = await connection.SendUpdateAsync(file, ct).ConfigureAwait(false)).ConfigureAwait(false);
        return outcome;
    }

    public async ValueTask DisposeAsync()
    {
        List<Entry> all;
        lock (_gate)
        {
            if (_closed)
            {
                return;
            }

            _closed = true;
            all = [.. _entries.Values];
            _entries.Clear();
        }

        foreach (var entry in all)
        {
            entry.Cts.Cancel();
        }

        await Task.WhenAll(all.Select(e => e.Connection).OfType<TConnection>().Select(CloseAsync)).ConfigureAwait(false);
    }

    // Under _gate. The entry is in the dictionary, and Dialling set, before the dial can finish.
    private Task<TConnection?> StartDial(RoomMember pc, Entry? entry)
    {
        entry ??= new Entry();
        _entries[pc.DeviceId] = entry;
        entry.TriedAt = _now();
        var dialled = new TaskCompletionSource<TConnection?>(TaskCreationOptions.RunContinuationsAsynchronously);
        entry.Dialling = dialled.Task;
        _ = DialAsync(pc, entry, dialled);
        return dialled.Task;
    }

    private async Task DialAsync(RoomMember pc, Entry entry, TaskCompletionSource<TConnection?> dialled)
    {
        TConnection? connection = null;
        Exception? failure = null;
        try
        {
            connection = await _dial(pc, entry.Cts.Token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            failure = e;
        }

        // Whatever happens below, the waiters in GetAsync must get their answer.
        try
        {
            bool current;
            var report = false;
            lock (_gate)
            {
                current = _entries.TryGetValue(pc.DeviceId, out var now) && ReferenceEquals(now, entry);
                entry.Dialling = null;
                if (current && connection is not null)
                {
                    entry.Connection = connection;
                    entry.Failing = false;
                }
                else if (current && failure is not null && !entry.Failing)
                {
                    entry.Failing = report = true;
                }
            }

            if (connection is not null && !current)
            {
                // Dropped, or the room connections closed, while it was dialling: not kept.
                _ = CloseAsync(connection);
                connection = null;
            }

            if (report)
            {
                _dialFailed(pc.DeviceId, failure!);
            }

            if (connection is not null)
            {
                _ = Task.Run(() => ReadAsync(pc.DeviceId, entry, connection));
                _ = Task.Run(() => ReadLockAsync(pc.DeviceId, entry, connection));
                _ = Task.Run(() => ReadVersionAsync(pc.DeviceId, entry, connection));
            }
        }
        finally
        {
            dialled.TrySetResult(connection);
        }
    }

    private async Task ReadAsync(string deviceId, Entry entry, TConnection connection)
    {
        try
        {
            while (true)
            {
                var picture = await connection.ReceivePictureAsync(entry.Cts.Token).ConfigureAwait(false);
                PictureArrived?.Invoke(deviceId, picture);
            }
        }
        catch (Exception)
        {
            // The connection ended, or was dropped: nothing more comes on it.
        }

        bool current;
        lock (_gate)
        {
            current = _entries.TryGetValue(deviceId, out var now) && ReferenceEquals(now, entry) && ReferenceEquals(entry.Connection, connection);
            if (current)
            {
                entry.Connection = null;
            }
        }

        if (current)
        {
            _ = CloseAsync(connection);
            Ended?.Invoke(deviceId);
        }
    }

    // The lock stream ending ends only this loop: the pictures decide whether the connection is over.
    private async Task ReadLockAsync(string deviceId, Entry entry, TConnection connection)
    {
        try
        {
            while (true)
            {
                switch (await connection.ReceiveLockStreamAsync(entry.Cts.Token).ConfigureAwait(false))
                {
                    case LockState { Locked: var locked }:
                        LockReported?.Invoke(deviceId, locked);
                        break;
                    case PowerState { Accepted: var accepted }:
                        PowerAnswered?.Invoke(deviceId, accepted);
                        break;
                    case WebsiteState { Opened: var opened }:
                        WebsiteAnswered?.Invoke(deviceId, opened);
                        break;
                }
            }
        }
        catch (Exception)
        {
            // The lock stream or the connection ended, or was dropped: no more reports.
        }
    }

    // A failure ends only the version report: the pictures decide whether the connection is over.
    private async Task ReadVersionAsync(string deviceId, Entry entry, TConnection connection)
    {
        try
        {
            if (await connection.AskVersionAsync(entry.Cts.Token).ConfigureAwait(false) is { } version)
            {
                VersionReported?.Invoke(deviceId, version);
            }
        }
        catch (Exception e)
        {
            Trace.TraceInformation("PC {0} did not say its version: {1}", deviceId, e.Message);
        }
    }

    private async Task SendAsync(string deviceId, Func<TConnection, CancellationToken, Task> send)
    {
        try
        {
            TConnection? connection;
            Entry? entry;
            lock (_gate)
            {
                _entries.TryGetValue(deviceId, out entry);
                connection = entry?.Connection;
            }

            if (connection is not null)
            {
                await send(connection, entry!.Cts.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            // A PC that cannot be reached stays as it was; the wall shows that it did not answer.
            Trace.TraceInformation("A request to PC {0} failed: {1}", deviceId, e.Message);
        }
    }

    /// <summary>Best effort and bounded: closing is how a PC is told its connection is over. Never throws.</summary>
    private static async Task CloseAsync(TConnection connection)
    {
        try
        {
            await connection.DisposeAsync().AsTask().WaitAsync(CloseWait).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Gone already, or still closing in the background: either way nothing more is read from it.
        }
    }

    private sealed class Entry
    {
        public CancellationTokenSource Cts { get; } = new();
        public DateTimeOffset TriedAt { get; set; }
        public Task<TConnection?>? Dialling { get; set; }
        public TConnection? Connection { get; set; }
        public bool Failing { get; set; }
    }
}
