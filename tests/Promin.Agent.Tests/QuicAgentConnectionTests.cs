using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Promin.Master.Services;
using Promin.Protocol.Messages;
using Promin.Protocol.Transport;

namespace Promin.Agent.Tests;

/// <summary>The agent's end of a console PC's connection, over real QUIC on loopback.</summary>
public class QuicAgentConnectionTests
{
    private const string ConsoleId = "console-1";
    private const string AgentId = "agent-1";

    /// <summary>
    /// The network between the two ends, one UDP hop on loopback. Pulled, nothing crosses it any more, which from the
    /// agent's side is what a killed console PC looks like: nobody acknowledges anything.
    /// </summary>
    private sealed class Cable : IDisposable
    {
        private readonly UdpClient _towardConsole = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly UdpClient _towardAgent = new(new IPEndPoint(IPAddress.Loopback, 0));
        private readonly CancellationTokenSource _stop = new();
        private volatile IPEndPoint? _console;
        private volatile bool _pulled;
        private int _toLose;

        public Cable(IPEndPoint agent)
        {
            _ = CarryToAgentAsync(agent);
            _ = CarryToConsoleAsync();
        }

        public IPEndPoint Endpoint => (IPEndPoint)_towardConsole.Client.LocalEndPoint!;

        public void Pull() => _pulled = true;

        public void LoseTheNextDatagramToTheAgent() => Volatile.Write(ref _toLose, 1);

        public void Dispose()
        {
            _stop.Cancel();
            _towardConsole.Dispose();
            _towardAgent.Dispose();
            _stop.Dispose();
        }

        private async Task CarryToAgentAsync(IPEndPoint agent)
        {
            try
            {
                while (true)
                {
                    var datagram = await _towardConsole.ReceiveAsync(_stop.Token);
                    _console = datagram.RemoteEndPoint;
                    if (!_pulled && Interlocked.Exchange(ref _toLose, 0) == 0)
                    {
                        await _towardAgent.SendAsync(datagram.Buffer, agent, _stop.Token);
                    }
                }
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }

        private async Task CarryToConsoleAsync()
        {
            try
            {
                while (true)
                {
                    var datagram = await _towardAgent.ReceiveAsync(_stop.Token);
                    if (!_pulled && _console is { } console)
                    {
                        await _towardConsole.SendAsync(datagram.Buffer, console, _stop.Token);
                    }
                }
            }
            catch (Exception e) when (e is SocketException or OperationCanceledException or ObjectDisposedException)
            {
            }
        }
    }

    /// <summary>A console PC connected to an agent through a <see cref="Cable"/>.</summary>
    private sealed class Rig : IAsyncDisposable
    {
        private readonly TempDirectory _temp = new();
        private readonly X509Certificate2 _consoleCertificate = SelfSignedCertificateFactory.Create(ConsoleId);
        private readonly X509Certificate2 _agentCertificate = SelfSignedCertificateFactory.Create(AgentId);
        private readonly List<QuicControlChannel> _consoleStreams = [];
        private QuicAgentListener? _listener;
        private Cable? _cable;
        private QuicChannel? _consoleChannel;

        public QuicAgentConnection Connection { get; private set; } = null!;

        public QuicChannel ConsoleChannel => _consoleChannel!;

        public void PullTheCable() => _cable!.Pull();

        public void LoseTheNextDatagramToTheAgent() => _cable!.LoseTheNextDatagramToTheAgent();

        public async Task ConnectAsync(CancellationToken ct)
        {
            _listener = new QuicAgentListener(_agentCertificate, Pins(ConsoleId, _consoleCertificate), port: 0, IPAddress.Loopback);
            await _listener.StartAsync(ct);
            _cable = new Cable(new IPEndPoint(IPAddress.Loopback, _listener.LocalEndPoint.Port));

            var accepted = _listener.AcceptAsync(ct);
            _consoleChannel = await new QuicMasterConnector(_consoleCertificate, Pins(AgentId, _agentCertificate))
                .ConnectAsync(_cable.Endpoint, AgentId, ct);
            Connection = new QuicAgentConnection(await accepted);
        }

        /// <summary>Opens a send, the lock stream and the control stream, and waits for the agent to sort the last two.</summary>
        public async Task OpenStreamsAsync(CancellationToken ct)
        {
            await OpenStreamAsync(new SendFiles(1, Open: false), ct); // left queued: nothing takes it
            await OpenStreamAsync(new WatchLock(), ct);
            await OpenStreamAsync(new StopBroadcast(), ct);
            await Connection.AcceptLockStreamAsync(ct);
            await Connection.ReceiveControlAsync(ct);
        }

        public async ValueTask DisposeAsync()
        {
            if (_consoleChannel is not null)
            {
                await _consoleChannel.DisposeAsync();
            }

            foreach (var stream in _consoleStreams)
            {
                await stream.DisposeAsync();
            }

            _cable?.Dispose();
            if (_listener is not null)
            {
                await _listener.DisposeAsync();
            }

            _consoleCertificate.Dispose();
            _agentCertificate.Dispose();
            _temp.Dispose();
        }

        /// <summary>Opens a stream from the console PC that begins with <paramref name="first"/>.</summary>
        public async Task<QuicControlChannel> OpenStreamAsync(ControlMessage first, CancellationToken ct)
        {
            var stream = await _consoleChannel!.OpenControlChannelAsync(ct);
            _consoleStreams.Add(stream);
            await stream.SendAsync(first, ct);
            return stream;
        }

        private PeerCertificateStore Pins(string deviceId, X509Certificate2 certificate)
        {
            var file = _temp.File($"pins-{deviceId}.json");
            File.WriteAllText(file, $"{{\"{deviceId}\":\"{PeerCertificateStore.ComputeThumbprint(certificate)}\"}}");
            var pins = new PeerCertificateStore();
            pins.Load(file);
            return pins;
        }
    }

    [Fact(Timeout = 30000)]
    public async Task TheUpdateStreamIsSorted_AndASecondIsAborted()
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        await using var rig = new Rig();
        await rig.ConnectAsync(deadline.Token);

        var console = await rig.OpenStreamAsync(new AskVersion(), deadline.Token);
        var agent = await rig.Connection.AcceptUpdateStreamAsync(deadline.Token);
        await agent.SendAsync(new AgentVersion("0.3.0"), deadline.Token);
        Assert.Equal(new AgentVersion("0.3.0"), await console.ReceiveAsync(deadline.Token));

        var second = await rig.OpenStreamAsync(new AskVersion(), deadline.Token);
        var ended = await Assert.ThrowsAnyAsync<Exception>(() => second.ReceiveAsync(deadline.Token));
        Assert.IsNotAssignableFrom<OperationCanceledException>(ended);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_ThrowsNothing_AndDoesNotWaitForAConsolePcThatHasGone(bool gone)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = new Rig();
        await rig.ConnectAsync(ct);
        await rig.OpenStreamsAsync(ct);
        if (gone)
        {
            rig.PullTheCable();
        }

        await rig.Connection.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), ct);
    }

    [Fact]
    public async Task AnUnlockSentJustBeforeTheConsoleCloses_ArrivesDespiteALostDatagram()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = new Rig();
        await rig.ConnectAsync(ct);
        var console = new QuicPcConnection(rig.ConsoleChannel);
        await console.SendLockAsync("Break", ct);
        var lockStream = await rig.Connection.AcceptLockStreamAsync(ct);
        Assert.IsType<LockPc>(await lockStream.ReceiveAsync(ct));

        rig.LoseTheNextDatagramToTheAgent();
        await console.SendUnlockAsync(ct);
        await console.DisposeAsync();

        Assert.IsType<UnlockPc>(await lockStream.ReceiveAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct));
        await rig.Connection.DisposeAsync();
    }

    [Fact]
    public async Task AWebsiteOrder_ReachesTheAgent_AndItsAnswerReachesTheConsoleBetweenLockReports()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var rig = new Rig();
        await rig.ConnectAsync(ct);
        await using var console = new QuicPcConnection(rig.ConsoleChannel);
        await console.SendOpenWebsiteAsync("https://forms.gle/abc", ct);
        var lockStream = await rig.Connection.AcceptLockStreamAsync(ct);
        Assert.Equal(new OpenWebsite("https://forms.gle/abc"), await lockStream.ReceiveAsync(ct));

        await lockStream.SendAsync(new LockState(Locked: true), ct);
        await lockStream.SendAsync(new WebsiteState(Opened: true), ct);
        await lockStream.SendAsync(new LockState(Locked: true), ct);

        Assert.Equal(new LockState(Locked: true), await console.ReceiveLockStreamAsync(ct));
        Assert.Equal(new WebsiteState(Opened: true), await console.ReceiveLockStreamAsync(ct));
        Assert.Equal(new LockState(Locked: true), await console.ReceiveLockStreamAsync(ct));
    }
}
