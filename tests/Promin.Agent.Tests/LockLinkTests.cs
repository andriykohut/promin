using System.Threading.Channels;
using Promin.Protocol.Messages;
using Promin.Protocol.Pairing;

namespace Promin.Agent.Tests;

/// <summary>The lock stream as the agent handles it, over a fake channel and a <see cref="ScreenLock"/> on fakes.</summary>
public class LockLinkTests
{
    private sealed class FakeChannel : IControlChannel
    {
        public Channel<ControlMessage> FromConsole { get; } = Channel.CreateUnbounded<ControlMessage>();
        public Channel<ControlMessage> ToConsole { get; } = Channel.CreateUnbounded<ControlMessage>();

        public Task SendAsync(ControlMessage message, CancellationToken ct) => ToConsole.Writer.WriteAsync(message, ct).AsTask();

        public Task<ControlMessage> ReceiveAsync(CancellationToken ct) => FromConsole.Reader.ReadAsync(ct).AsTask();
    }

    private sealed class FakeConnection(FakeChannel channel) : IAgentConnection
    {
        public Task<IControlChannel> AcceptLockStreamAsync(CancellationToken ct) => Task.FromResult<IControlChannel>(channel);
        public Task<IControlChannel> AcceptRemoteStreamAsync(CancellationToken ct) => new TaskCompletionSource<IControlChannel>().Task.WaitAsync(ct);
        public Task<IByteChannel> AcceptUpdateStreamAsync(CancellationToken ct) => new TaskCompletionSource<IByteChannel>().Task.WaitAsync(ct);

        public Task<IIncomingSend> AcceptSendAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task<ControlMessage> ReceiveControlAsync(CancellationToken ct) => throw new NotSupportedException();

        public ValueTask<byte[]> ReceiveVideoFrameAsync(CancellationToken ct) => throw new NotSupportedException();

        public Task SendControlAsync(ControlMessage message, CancellationToken ct) => throw new NotSupportedException();
    }

    private sealed class Rig : IDisposable
    {
        private readonly TempDirectory _dir = new();
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(20));
        private readonly List<string> _calls = [];
        private readonly List<string> _log = [];

        public Rig(bool mayLock = true, bool locked = false, Action? onShow = null, bool powerAnswer = true, bool websiteAnswer = true)
        {
            Window = new FakeScreen(_calls) { OnShow = onShow };
            Screen = new ScreenLock(new LockFile(Path.Combine(_dir.Path, "lock"), _log.Add), Window, new FakeInput(_calls), new LockLog(_log.Add));
            if (locked)
            {
                Screen.Lock("x");
            }

            bool Power(PowerAction action)
            {
                Powers.Add(action);
                return powerAnswer;
            }

            Task<bool> OpenWebsite(string address)
            {
                Websites.Add(address);
                return Task.FromResult(websiteAnswer);
            }

            Running = new LockLink(Screen, mayLock, Power, OpenWebsite, _log.Add).RunAsync(new FakeConnection(Channel), _stop.Token);
        }

        public FakeChannel Channel { get; } = new();
        public FakeScreen Window { get; }
        public ScreenLock Screen { get; }
        public Task Running { get; }
        public List<PowerAction> Powers { get; } = [];
        public List<string> Websites { get; } = [];
        public IReadOnlyList<string> Calls => _calls;
        public IReadOnlyList<string> Log => _log;

        public async Task<LockState> NextStateAsync() =>
            Assert.IsType<LockState>(await Channel.ToConsole.Reader.ReadAsync(_stop.Token));

        /// <summary>Reads the opening state, sends the order, and returns the answer that follows it.</summary>
        public async Task<TAnswer> SendOrderAsync<TAnswer>(ControlMessage order)
        {
            await NextStateAsync();
            await Channel.FromConsole.Writer.WriteAsync(order);
            return Assert.IsType<TAnswer>(await Channel.ToConsole.Reader.ReadAsync(_stop.Token));
        }

        public Task<PowerState> SendPowerAsync(PowerPc order) => SendOrderAsync<PowerState>(order);

        public Task<WebsiteState> SendWebsiteAsync(string address) => SendOrderAsync<WebsiteState>(new OpenWebsite(address));

        public async Task<LockState> SendAsync(ControlMessage message)
        {
            await NextStateAsync();
            await Channel.FromConsole.Writer.WriteAsync(message);
            return await NextStateAsync();
        }

        public void Dispose()
        {
            _stop.Cancel();
            Screen.Dispose();
            _stop.Dispose();
            _dir.Dispose();
        }
    }

    [Fact]
    public async Task AnUnlockByControl_IsReportedAtOnce()
    {
        using var rig = new Rig(locked: true);
        Assert.True((await rig.NextStateAsync()).Locked);

        Assert.True(rig.Screen.TryStartControl());

        Assert.False((await rig.NextStateAsync()).Locked);
    }

    [Fact]
    public async Task Connecting_ReportsTheStateAtOnce()
    {
        using var rig = new Rig(locked: true);

        Assert.True((await rig.NextStateAsync()).Locked);
    }

    [Fact]
    public async Task LockPc_LocksThePc_AndReports()
    {
        using var rig = new Rig();

        Assert.True((await rig.SendAsync(new LockPc("Back soon"))).Locked);
        Assert.True(rig.Screen.IsLocked);
        Assert.Contains("show:Back soon", rig.Calls);
    }

    [Fact]
    public async Task UnlockPc_UnlocksThePc_AndReports()
    {
        using var rig = new Rig(locked: true);

        Assert.False((await rig.SendAsync(new UnlockPc())).Locked);
        Assert.False(rig.Screen.IsLocked);
    }

    [Fact]
    public async Task LockPc_LongerThanTheLimit_IsRefused()
    {
        using var rig = new Rig();

        Assert.False((await rig.SendAsync(new LockPc(new string('a', LockLimits.MaxMessageLength + 1)))).Locked);
        Assert.False(rig.Screen.IsLocked);
        Assert.Contains(rig.Log, line => line.Contains("refused"));
    }

    [Fact]
    public async Task LockPc_FromTheConsoleOnThisPc_IsRefused()
    {
        using var rig = new Rig(mayLock: false);

        Assert.False((await rig.SendAsync(new LockPc("Back soon"))).Locked);
        Assert.False(rig.Screen.IsLocked);
    }

    [Fact]
    public async Task UnlockPc_FromTheConsoleOnThisPc_StillWorks()
    {
        using var rig = new Rig(mayLock: false, locked: true);

        Assert.False((await rig.SendAsync(new UnlockPc())).Locked);
        Assert.False(rig.Screen.IsLocked);
    }

    [Fact]
    public async Task PowerPc_AsksWindows_AndAnswersYes()
    {
        using var rig = new Rig();

        Assert.True((await rig.SendPowerAsync(new PowerPc(PowerAction.ShutDown))).Accepted);
        Assert.Equal([PowerAction.ShutDown], rig.Powers);
    }

    [Fact]
    public async Task PowerPc_WhenWindowsRefuses_AnswersNo()
    {
        using var rig = new Rig(powerAnswer: false);

        Assert.False((await rig.SendPowerAsync(new PowerPc(PowerAction.Restart))).Accepted);
        Assert.Equal([PowerAction.Restart], rig.Powers);
    }

    [Fact]
    public async Task PowerPc_FromTheConsoleOnThisPc_IsRefused()
    {
        using var rig = new Rig(mayLock: false);

        Assert.False((await rig.SendPowerAsync(new PowerPc(PowerAction.ShutDown))).Accepted);
        Assert.Empty(rig.Powers);
        Assert.Contains(rig.Log, line => line.Contains("refused"));
    }

    [Fact]
    public async Task PowerPc_WithAnUnknownAction_IsRefused()
    {
        using var rig = new Rig();

        Assert.False((await rig.SendPowerAsync(new PowerPc((PowerAction)7))).Accepted);
        Assert.Empty(rig.Powers);
        Assert.Contains(rig.Log, line => line.Contains("refused"));
    }

    [Fact]
    public async Task PowerPc_IsFollowedByTheLockState()
    {
        using var rig = new Rig(locked: true);

        await rig.SendPowerAsync(new PowerPc(PowerAction.Restart));

        Assert.True((await rig.NextStateAsync()).Locked);
    }

    [Fact]
    public async Task OpenWebsite_OpensTheAddress_AndAnswersYes()
    {
        using var rig = new Rig();

        Assert.True((await rig.SendWebsiteAsync("https://forms.gle/abc")).Opened);
        Assert.Equal(["https://forms.gle/abc"], rig.Websites);
    }

    [Fact]
    public async Task OpenWebsite_WhenWindowsCannot_AnswersNo()
    {
        using var rig = new Rig(websiteAnswer: false);

        Assert.False((await rig.SendWebsiteAsync("https://forms.gle/abc")).Opened);
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("ms-settings:display")]
    [InlineData("forms.gle/abc")]
    public async Task OpenWebsite_ThatIsNotAWebAddress_IsRefused_AndNothingOpens(string address)
    {
        using var rig = new Rig();

        Assert.False((await rig.SendWebsiteAsync(address)).Opened);
        Assert.Empty(rig.Websites);
        Assert.Contains(rig.Log, line => line.Contains("refused"));
    }

    [Fact]
    public async Task OpenWebsite_OpensTheEscapedAddress()
    {
        using var rig = new Rig();

        await rig.SendWebsiteAsync("https://example.com/a b");

        Assert.Equal(["https://example.com/a%20b"], rig.Websites);
    }

    [Fact]
    public async Task OpenWebsite_OnALockedPc_Opens_AndTheLockStays()
    {
        using var rig = new Rig(locked: true);

        Assert.True((await rig.SendWebsiteAsync("https://forms.gle/abc")).Opened);
        Assert.True((await rig.NextStateAsync()).Locked);
    }

    [Fact]
    public async Task OpenWebsite_FromTheConsoleOnThisPc_Opens()
    {
        using var rig = new Rig(mayLock: false);

        Assert.True((await rig.SendWebsiteAsync("https://forms.gle/abc")).Opened);
    }

    [Fact]
    public async Task TheStreamEnding_LeavesTheLockOn()
    {
        using var rig = new Rig(locked: true);
        await rig.NextStateAsync();

        rig.Channel.FromConsole.Writer.Complete(new IOException("the stream ended"));
        await rig.Running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(rig.Screen.IsLocked);
    }

    [Fact]
    public async Task ALockThatComesBackByItself_IsReported()
    {
        using var rig = new Rig();
        rig.Window.CanShow = false;
        Assert.False((await rig.SendAsync(new LockPc("Back soon"))).Locked);
        rig.Window.CanShow = true;

        rig.Screen.Restore();

        Assert.True((await rig.NextStateAsync()).Locked);
    }

    [Fact]
    public async Task AReportOfARestore_DoesNotStopTheMessages()
    {
        using var rig = new Rig();
        rig.Window.CanShow = false;
        await rig.SendAsync(new LockPc("Back soon"));
        rig.Window.CanShow = true;
        rig.Screen.Restore();
        await rig.NextStateAsync();

        await rig.Channel.FromConsole.Writer.WriteAsync(new UnlockPc(), TestContext.Current.CancellationToken);

        Assert.False((await rig.NextStateAsync()).Locked);
    }

    [Fact]
    public async Task ARestoreThatChangesNothing_IsNotReported()
    {
        using var rig = new Rig(locked: true);
        await rig.NextStateAsync();

        rig.Screen.Restore();
        await rig.Channel.FromConsole.Writer.WriteAsync(new UnlockPc(), TestContext.Current.CancellationToken);

        // A report of the restore would come first, and read true.
        Assert.False((await rig.NextStateAsync()).Locked);
    }

    [Fact]
    public async Task ARestoreThatFails_IsNotReported()
    {
        using var rig = new Rig();
        rig.Window.CanShow = false;
        await rig.SendAsync(new LockPc("Back soon"));

        rig.Screen.Restore();
        await rig.Channel.FromConsole.Writer.WriteAsync(new LockPc(new string('a', LockLimits.MaxMessageLength + 1)), TestContext.Current.CancellationToken);

        Assert.False((await rig.NextStateAsync()).Locked);
        Assert.False(rig.Channel.ToConsole.Reader.TryRead(out _));
    }

    [Fact]
    public async Task ARestoreAfterTheStreamEnded_ReportsNothing()
    {
        using var rig = new Rig();
        rig.Window.CanShow = false;
        await rig.SendAsync(new LockPc("Back soon"));
        rig.Channel.FromConsole.Writer.Complete(new IOException("the stream ended"));
        await rig.Running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        rig.Window.CanShow = true;

        rig.Screen.Restore();

        Assert.True(rig.Screen.IsLocked);
        Assert.False(rig.Channel.ToConsole.Reader.TryRead(out _));
    }

    [Fact]
    public async Task AReportThatCannotBeSent_EndsTheRun_Silently()
    {
        using var rig = new Rig();
        rig.Window.CanShow = false;
        await rig.SendAsync(new LockPc("Back soon"));
        rig.Window.CanShow = true;
        rig.Channel.ToConsole.Writer.Complete();

        rig.Screen.Restore();
        await rig.Running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.DoesNotContain(rig.Log, line => line.Contains("failure"));
    }

    [Fact]
    public async Task AnUnexpectedFailure_IsLogged_WithoutTheMessage()
    {
        using var rig = new Rig(onShow: () => throw new InvalidOperationException("window failed"));
        await rig.NextStateAsync();

        await rig.Channel.FromConsole.Writer.WriteAsync(new LockPc("secret words"), TestContext.Current.CancellationToken);
        await rig.Running.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.Contains(rig.Log, line => line.Contains("InvalidOperationException"));
        Assert.DoesNotContain(rig.Log, line => line.Contains("secret words"));
    }
}
