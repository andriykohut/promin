using System.Diagnostics;
using System.Threading.Channels;
using Promin.Master.Core.Control;
using Promin.Master.Core.Rooms;
using Promin.Master.Core.Tests.TestDoubles;
using Promin.Master.Core.Updates;
using Promin.Master.Core.Wall;
using Promin.Protocol.Messages;
using Promin.Protocol.Updates;

namespace Promin.Master.Core.Tests.Wall;

public sealed class RoomConnectionsTests
{
    private sealed class FakeConnection : IPcConnection
    {
        private readonly Channel<byte[]> _pictures = Channel.CreateUnbounded<byte[]>();
        private readonly Channel<ControlMessage> _states = Channel.CreateUnbounded<ControlMessage>();

        public bool Disposed { get; private set; }
        public bool NeverCloses { get; init; }
        public bool FailSends { get; init; }
        public List<string> Locks { get; } = [];
        public int Unlocks { get; private set; }
        public List<PowerAction> Powers { get; } = [];
        public List<string> Websites { get; } = [];
        public IControlSession? Session { get; init; }
        public bool RefuseControl { get; init; }

        /// <summary>What the agent answers to the version question; null for a version that does not read.</summary>
        public string? Version { get; init; } = "0.3.0";

        public UpdateOutcome UpdateAnswer { get; init; } = UpdateOutcome.Accepted;
        public bool FailUpdate { get; init; }
        public List<UpdateFile> Updates { get; } = [];

        public void Send(byte[] picture) => _pictures.Writer.TryWrite(picture);

        public void SendReport(bool locked) => _states.Writer.TryWrite(new LockState(locked));

        public void SendPowerAnswer(bool accepted) => _states.Writer.TryWrite(new PowerState(accepted));

        public void SendWebsiteAnswer(bool opened) => _states.Writer.TryWrite(new WebsiteState(opened));

        public void EndLockStream() => _states.Writer.TryComplete();

        public void End() => _pictures.Writer.TryComplete();

        public ValueTask<byte[]> ReceivePictureAsync(CancellationToken ct) => _pictures.Reader.ReadAsync(ct);

        public Task<ControlMessage> ReceiveLockStreamAsync(CancellationToken ct) => _states.Reader.ReadAsync(ct).AsTask();

        public Task SendLockAsync(string message, CancellationToken ct)
        {
            if (FailSends)
            {
                throw new IOException("stream reset");
            }

            Locks.Add(message);
            return Task.CompletedTask;
        }

        public Task SendUnlockAsync(CancellationToken ct)
        {
            if (FailSends)
            {
                throw new IOException("stream reset");
            }

            Unlocks++;
            return Task.CompletedTask;
        }

        public Task SendPowerAsync(PowerAction action, CancellationToken ct)
        {
            lock (Powers)
            {
                Powers.Add(action);
            }

            return Task.CompletedTask;
        }

        public Task SendOpenWebsiteAsync(string address, CancellationToken ct)
        {
            lock (Websites)
            {
                Websites.Add(address);
            }

            return Task.CompletedTask;
        }

        public Task<IControlSession> StartViewingAsync(CancellationToken ct) =>
            RefuseControl ? throw new ControlRefusedException() : Task.FromResult(Session!);

        public Task<ReleaseVersion?> AskVersionAsync(CancellationToken ct) =>
            Task.FromResult(ReleaseVersion.TryParse(Version, out var version) ? version : null);

        public Task<UpdateOutcome> SendUpdateAsync(UpdateFile file, CancellationToken ct)
        {
            if (FailUpdate)
            {
                throw new IOException("stream reset");
            }

            Updates.Add(file);
            return Task.FromResult(UpdateAnswer);
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            _states.Writer.TryComplete();
            _pictures.Writer.TryComplete();
            return NeverCloses ? new ValueTask(new TaskCompletionSource().Task) : ValueTask.CompletedTask;
        }
    }

    private DateTimeOffset _now = new(2026, 10, 15, 9, 0, 0, TimeSpan.Zero);
    private readonly List<RoomMember> _dials = [];
    private readonly List<(string Id, Exception Failure)> _failures = [];
    private readonly List<string> _ended = [];
    private readonly List<(string Id, byte[] Picture)> _pictures = [];
    private readonly List<(string Id, bool Locked)> _lockReports = [];
    private readonly List<(string Id, bool Accepted)> _powerAnswers = [];
    private readonly List<(string Id, bool Opened)> _websiteAnswers = [];
    private readonly List<(string Id, ReleaseVersion Version)> _versions = [];
    private Func<RoomMember, Task<FakeConnection>> _answer = _ => Task.FromResult(new FakeConnection());

    private RoomConnections<FakeConnection> Build()
    {
        var connections = new RoomConnections<FakeConnection>(
            (pc, _) =>
            {
                lock (_dials)
                {
                    _dials.Add(pc);
                }

                return _answer(pc);
            },
            () => _now,
            (id, failure) => _failures.Add((id, failure)));
        connections.Ended += id =>
        {
            lock (_ended)
            {
                _ended.Add(id);
            }
        };
        connections.PictureArrived += (id, picture) =>
        {
            lock (_pictures)
            {
                _pictures.Add((id, picture));
            }
        };
        connections.LockReported += (id, locked) =>
        {
            lock (_lockReports)
            {
                _lockReports.Add((id, locked));
            }
        };
        connections.PowerAnswered += (id, accepted) =>
        {
            lock (_powerAnswers)
            {
                _powerAnswers.Add((id, accepted));
            }
        };
        connections.WebsiteAnswered += (id, opened) =>
        {
            lock (_websiteAnswers)
            {
                _websiteAnswers.Add((id, opened));
            }
        };
        connections.VersionReported += (id, version) =>
        {
            lock (_versions)
            {
                _versions.Add((id, version));
            }
        };
        return connections;
    }

    private static RoomMember Pc(string address = "192.168.1.21") =>
        new("device-01", "PC-01", address, 17843, new DateOnly(2026, 9, 22), true);

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.Elapsed > TimeSpan.FromSeconds(5))
            {
                Assert.Fail($"Timed out waiting for: {what}");
            }

            await Task.Delay(1);
        }
    }

    private static UpdateFile Setup() =>
        new("Promin-Agent-Setup.exe", ReleaseVersion.TryParse("0.4.0", out var v) ? v : throw new FormatException(), [1, 2, 3]);

    [Fact]
    public async Task TheVersion_IsReportedOnceAfterConnecting()
    {
        await using var connections = Build();
        connections.Want(Pc());

        await Eventually(() => _versions.Count == 1, "the version report");
        Assert.Equal(("device-01", "0.3.0"), (_versions[0].Id, _versions[0].Version.ToString()));
    }

    [Fact]
    public async Task AnUnreadableVersion_IsNotReported()
    {
        _answer = _ => Task.FromResult(new FakeConnection { Version = "garbage" });
        await using var connections = Build();
        connections.Want(Pc());
        await connections.GetAsync(Pc(), TestContext.Current.CancellationToken);
        await Task.Delay(50, TestContext.Current.CancellationToken);

        Assert.Empty(_versions);
    }

    [Fact]
    public async Task AnUpdate_GoesToTheOpenConnection_AndReturnsItsAnswer()
    {
        var connection = new FakeConnection { UpdateAnswer = UpdateOutcome.NotNewer };
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        await connections.GetAsync(Pc(), TestContext.Current.CancellationToken);

        Assert.Equal(UpdateOutcome.NotNewer, await connections.UpdateAsync("device-01", Setup()));
        Assert.Single(connection.Updates);
    }

    [Fact]
    public async Task AnUpdate_ToAPcWithNoConnection_IsNull()
    {
        await using var connections = Build();
        Assert.Null(await connections.UpdateAsync("device-01", Setup()));
    }

    [Fact]
    public async Task AnUpdate_WhoseConnectionEnds_IsNull()
    {
        _answer = _ => Task.FromResult(new FakeConnection { FailUpdate = true });
        await using var connections = Build();
        await connections.GetAsync(Pc(), TestContext.Current.CancellationToken);

        Assert.Null(await connections.UpdateAsync("device-01", Setup()));
    }

    [Fact]
    public async Task Want_DialsOnce_WhileThePcIsBeingDialled()
    {
        var pending = new TaskCompletionSource<FakeConnection>();
        _answer = _ => pending.Task;
        await using var connections = Build();

        connections.Want(Pc());
        connections.Want(Pc());

        Assert.Single(_dials);
    }

    [Fact]
    public async Task Want_DoesNotDial_APcThatIsConnected()
    {
        await using var connections = Build();

        connections.Want(Pc());
        _now += TimeSpan.FromMinutes(1);
        connections.Want(Pc());

        Assert.Single(_dials);
    }

    [Fact]
    public async Task AFailedDial_IsRetriedEveryFiveSeconds_AndIsReportedOnce_HoweverOftenItFails()
    {
        _answer = _ => Task.FromException<FakeConnection>(new InvalidOperationException("refused"));
        await using var connections = Build();

        connections.Want(Pc());
        _now += TimeSpan.FromSeconds(4);
        connections.Want(Pc());
        Assert.Single(_dials);

        for (var i = 0; i < 5; i++)
        {
            _now += TimeSpan.FromSeconds(5);
            connections.Want(Pc());
        }

        Assert.Equal(6, _dials.Count);
        Assert.Equal("refused", Assert.Single(_failures).Failure.Message);
    }

    [Fact]
    public async Task AFailureAfterASuccess_IsReportedAgain()
    {
        var connection = new FakeConnection();
        var answers = new Queue<Func<Task<FakeConnection>>>([
            () => Task.FromException<FakeConnection>(new InvalidOperationException("first")),
            () => Task.FromResult(connection),
            () => Task.FromException<FakeConnection>(new InvalidOperationException("again")),
        ]);
        _answer = _ => answers.Dequeue()();
        await using var connections = Build();

        connections.Want(Pc());
        _now += TimeSpan.FromSeconds(5);
        connections.Want(Pc());
        connection.End();
        await Eventually(() => _ended.Count == 1, "the connection ended");
        _now += TimeSpan.FromSeconds(5);
        connections.Want(Pc());

        Assert.Equal(["first", "again"], _failures.Select(f => f.Failure.Message));
    }

    [Fact]
    public async Task AConnectionThatEnds_IsReportedEnded_Closed_AndDialledAgainAtTheNewAddress()
    {
        var first = new FakeConnection();
        _answer = _ => Task.FromResult(first);
        await using var connections = Build();
        connections.Want(Pc("192.168.1.21"));

        first.End();
        await Eventually(() => _ended.Count == 1, "the end reported");
        Assert.True(first.Disposed);

        _answer = _ => Task.FromResult(new FakeConnection());
        _now += RoomConnections<FakeConnection>.DialGap;
        connections.Want(Pc("192.168.1.99"));

        Assert.Equal(["192.168.1.21", "192.168.1.99"], _dials.Select(d => d.LastAddress));
    }

    [Fact]
    public async Task Pictures_AreRelayed_WithThePcsId_AnEmptyOneToo()
    {
        var connection = new FakeConnection();
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        connections.Want(Pc());

        connection.Send([0xFF, 0xD8, 1]);
        connection.Send([]);

        await Eventually(() => _pictures.Count == 2, "two pictures");
        Assert.Equal("device-01", _pictures[0].Id);
        Assert.Equal([0xFF, 0xD8, 1], _pictures[0].Picture);
        Assert.Empty(_pictures[1].Picture);
    }

    [Fact]
    public async Task ALockReport_IsRaisedWithThePcsId()
    {
        var connection = new FakeConnection();
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        connections.Want(Pc());

        connection.SendReport(true);
        connection.SendReport(false);

        await Eventually(() => _lockReports.Count == 2, "two lock reports");
        Assert.Equal([("device-01", true), ("device-01", false)], _lockReports);
    }

    [Fact]
    public async Task Lock_GoesToThePcsConnection()
    {
        var connection = new FakeConnection();
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        connections.Want(Pc());
        await connections.GetAsync(Pc(), CancellationToken.None);

        connections.Lock("device-01", "Back in five");
        await connections.UnlockAsync("device-01");

        await Eventually(() => connection.Locks.Count == 1, "the lock sent");
        Assert.Equal(["Back in five"], connection.Locks);
        Assert.Equal(1, connection.Unlocks);
    }

    [Fact]
    public async Task APowerAnswer_IsRaisedWithThePcsId_BetweenLockReports()
    {
        var connection = new FakeConnection();
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        connections.Want(Pc());

        connection.SendReport(true);
        connection.SendPowerAnswer(true);
        connection.SendReport(false);

        await Eventually(() => _lockReports.Count == 2 && _powerAnswers.Count == 1, "two lock reports and a power answer");
        Assert.Equal([("device-01", true)], _powerAnswers);
        Assert.Equal([("device-01", true), ("device-01", false)], _lockReports);
    }

    [Fact]
    public async Task Power_GoesToThePcsConnection()
    {
        var connection = new FakeConnection();
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        connections.Want(Pc());
        await connections.GetAsync(Pc(), CancellationToken.None);

        connections.Power("device-01", PowerAction.Restart);

        await Eventually(() => connection.Powers.Count == 1, "the order sent");
        Assert.Equal([PowerAction.Restart], connection.Powers);
    }

    [Fact]
    public async Task Power_WithNoConnection_DoesNothing()
    {
        await using var connections = Build();

        connections.Power("device-01", PowerAction.ShutDown);

        Assert.Empty(_dials);
    }

    [Fact]
    public async Task AWebsiteAnswer_IsRaisedWithThePcsId_BetweenLockReports()
    {
        var connection = new FakeConnection();
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        connections.Want(Pc());

        connection.SendReport(true);
        connection.SendWebsiteAnswer(false);
        connection.SendReport(true);

        await Eventually(() => _lockReports.Count == 2 && _websiteAnswers.Count == 1, "two lock reports and a website answer");
        Assert.Equal([("device-01", false)], _websiteAnswers);
    }

    [Fact]
    public async Task OpenWebsite_GoesToThePcsConnection()
    {
        var connection = new FakeConnection();
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        connections.Want(Pc());
        await connections.GetAsync(Pc(), CancellationToken.None);

        connections.OpenWebsite("device-01", "https://forms.gle/abc");

        await Eventually(() => connection.Websites.Count == 1, "the order sent");
        Assert.Equal(["https://forms.gle/abc"], connection.Websites);
    }

    [Fact]
    public async Task Lock_WithNoConnection_DoesNothing()
    {
        await using var connections = Build();

        connections.Lock("device-01", "Back in five");

        Assert.Empty(_dials);
    }

    [Fact]
    public async Task Unlock_WithNoConnection_Completes()
    {
        await using var connections = Build();

        await connections.UnlockAsync("device-01");

        Assert.Empty(_dials);
    }

    [Fact]
    public async Task ASendThatFails_ThrowsNothing()
    {
        var connection = new FakeConnection { FailSends = true };
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        connections.Want(Pc());
        await connections.GetAsync(Pc(), CancellationToken.None);

        connections.Lock("device-01", "Back in five");
        await connections.UnlockAsync("device-01");

        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Empty(_ended);
    }

    [Fact]
    public async Task TheLockStreamEnding_LeavesThePicturesRunning()
    {
        var connection = new FakeConnection();
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        connections.Want(Pc());

        connection.EndLockStream();
        await Task.Delay(50, TestContext.Current.CancellationToken);
        connection.Send([1]);

        await Eventually(() => _pictures.Count == 1, "a picture after the lock stream ended");
        Assert.Empty(_ended);
        Assert.False(connection.Disposed);
    }

    [Fact]
    public async Task Drop_ClosesTheConnection_RaisesEnded_AndTheNextWantDialsAtOnce()
    {
        var connection = new FakeConnection();
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        connections.Want(Pc());

        connections.Drop("device-01");

        Assert.True(connection.Disposed);
        Assert.Equal(["device-01"], _ended);
        _answer = _ => Task.FromResult(new FakeConnection());
        connections.Want(Pc());
        Assert.Equal(2, _dials.Count);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.Single(_ended);   // the dropped connection's read loop does not report it a second time
    }

    [Fact]
    public async Task ADialThatFinishesAfterDrop_IsClosed_NotKept()
    {
        var pending = new TaskCompletionSource<FakeConnection>();
        _answer = _ => pending.Task;
        await using var connections = Build();
        connections.Want(Pc());

        connections.Drop("device-01");
        var late = new FakeConnection();
        pending.SetResult(late);

        await Eventually(() => late.Disposed, "the late connection closed");
        var fresh = new FakeConnection();
        _answer = _ => Task.FromResult(fresh);
        Assert.Same(fresh, await connections.GetAsync(Pc(), CancellationToken.None));
    }

    [Fact]
    public async Task GetAsync_ReturnsTheOpenConnection_WithoutDialling()
    {
        var connection = new FakeConnection();
        _answer = _ => Task.FromResult(connection);
        await using var connections = Build();
        connections.Want(Pc());

        Assert.Same(connection, await connections.GetAsync(Pc(), CancellationToken.None));
        Assert.Single(_dials);
    }

    [Fact]
    public async Task GetAsync_DialsAtOnce_EvenWithinTheGap()
    {
        _answer = _ => Task.FromException<FakeConnection>(new InvalidOperationException("refused"));
        await using var connections = Build();
        connections.Want(Pc());

        var connection = new FakeConnection();
        _answer = _ => Task.FromResult(connection);

        Assert.Same(connection, await connections.GetAsync(Pc(), CancellationToken.None));
        Assert.Equal(2, _dials.Count);
    }

    [Fact]
    public async Task GetAsync_DuringADial_WaitsForThatDial()
    {
        var pending = new TaskCompletionSource<FakeConnection>();
        _answer = _ => pending.Task;
        await using var connections = Build();
        connections.Want(Pc());

        var got = connections.GetAsync(Pc(), CancellationToken.None);
        var connection = new FakeConnection();
        pending.SetResult(connection);

        Assert.Same(connection, await got);
        Assert.Single(_dials);
    }

    [Fact]
    public async Task GetAsync_IsNull_WhenThePcCannotBeReached()
    {
        _answer = _ => Task.FromException<FakeConnection>(new InvalidOperationException("refused"));
        await using var connections = Build();

        Assert.Null(await connections.GetAsync(Pc(), CancellationToken.None));
    }

    [Fact(Timeout = 10000)]
    public async Task GetAsync_ReturnsNull_EvenWhenTheDialFailedCallbackThrows()
    {
        _answer = _ => Task.FromException<FakeConnection>(new InvalidOperationException("refused"));
        await using var connections = new RoomConnections<FakeConnection>(
            (pc, _) => _answer(pc),
            () => _now,
            (_, _) => throw new InvalidOperationException("log is full"));

        Assert.Null(await connections.GetAsync(Pc(), TestContext.Current.CancellationToken));
    }

    [Fact(Timeout = 10000)]
    public async Task DisposeAsync_ClosesEveryConnection_WithinASecond_EvenOneThatNeverAnswers()
    {
        var silent = new FakeConnection { NeverCloses = true };
        _answer = _ => Task.FromResult(silent);
        var connections = Build();
        connections.Want(Pc());

        var clock = Stopwatch.StartNew();
        await connections.DisposeAsync().AsTask().WaitAsync(TestContext.Current.CancellationToken);

        Assert.True(silent.Disposed);
        Assert.InRange(clock.Elapsed, TimeSpan.Zero, TimeSpan.FromSeconds(2));
        connections.Want(Pc());
        Assert.Single(_dials);   // nothing is dialled once closed
    }

    [Fact]
    public async Task StartControl_GoesToThePcsConnection()
    {
        var session = new FakeControlSession();
        _answer = _ => Task.FromResult(new FakeConnection { Session = session });
        await using var connections = Build();
        await connections.GetAsync(Pc(), CancellationToken.None);

        Assert.Same(session, await connections.StartViewingAsync("device-01"));
    }

    [Fact]
    public async Task StartControl_Refused_GivesNull()
    {
        _answer = _ => Task.FromResult(new FakeConnection { RefuseControl = true });
        await using var connections = Build();
        await connections.GetAsync(Pc(), CancellationToken.None);

        Assert.Null(await connections.StartViewingAsync("device-01"));
    }

    [Fact]
    public async Task StartControl_WithNoConnection_GivesNull()
    {
        await using var connections = Build();

        Assert.Null(await connections.StartViewingAsync("device-01"));
    }
}
