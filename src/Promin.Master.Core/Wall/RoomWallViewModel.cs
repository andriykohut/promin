using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using Promin.Master.Core.Control;
using Promin.Master.Core.Rooms;
using Promin.Master.Core.Updates;
using Promin.Master.Core.Sending;
using Promin.Master.Core.Setup;
using Promin.Protocol.Messages;
using Promin.Protocol.Video;

namespace Promin.Master.Core.Wall;

/// <summary>
/// Everything the room wall says and does. The page binds to it and calls into it; nothing on
/// the page decides anything.
/// </summary>
/// <remarks>
/// <b>Nothing escapes.</b> Every public member is called from a click handler, a timer or a
/// navigation event, so none of them throws for anything a disk, the network or an agent PC can
/// do: a start that fails reads <see cref="WallMessage.BroadcastStopped"/>, a save that fails
/// leaves the room as it was and reads <see cref="WallMessage.RoomNotSaved"/>.
///
/// <b>Threads.</b> Every public member is called on the UI thread. <see cref="IDiscovery.Seen"/>,
/// <see cref="IBroadcastController.ClientLost"/> and <see cref="IBroadcastController.BroadcastFailed"/>
/// arrive on any thread and are marshalled through <c>runOnUiThread</c>;
/// <see cref="IRoomConnections.PictureArrived"/> and <see cref="IRoomConnections.Ended"/> too.
///
/// <b>State.</b> Presence and the broadcast's counters are read on <see cref="Tick"/>; an
/// announcement only records when a PC was seen. The subscriptions are made on the first
/// <see cref="Activate"/> and kept: the wall is the everyday screen and its page lives as long
/// as the window, so presence stays current while Set up devices is open.
/// </remarks>
public sealed class RoomWallViewModel : INotifyPropertyChanged
{
    /// <summary>A PC is online while it was seen within this time: three announcements.</summary>
    public static readonly TimeSpan PresenceTimeout = TimeSpan.FromSeconds(6);

    /// <summary>A PC is dropping frames while it dropped one within this time.</summary>
    public static readonly TimeSpan DropWindow = TimeSpan.FromSeconds(10);

    /// <summary>On air, a PC that could not be joined is not tried again sooner than this after the attempt started.</summary>
    private static readonly TimeSpan RejoinInterval = TimeSpan.FromSeconds(3);

    /// <summary>How long after a Lock or Unlock a PC may take to report the change before the bar names it.</summary>
    private static readonly TimeSpan LockReportWait = TimeSpan.FromSeconds(5);

    /// <summary>How long after a Shut down or Restart a PC may take to answer before the bar names it.</summary>
    private static readonly TimeSpan PowerAnswerWait = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long after Open a PC may take to answer before the bar names it: more than the agent PC gives its browser to
    /// start, so a PC that is only slow answers no rather than nothing.
    /// </summary>
    private static readonly TimeSpan WebsiteAnswerWait = TimeSpan.FromSeconds(10);

    /// <summary>The longest a PC that said yes to a Shut down or Restart reads Offline while it still announces itself.</summary>
    private static readonly TimeSpan GoingDownWait = TimeSpan.FromSeconds(60);

    /// <summary>How long removing a locked PC waits for its unlock to be sent before the connection is dropped.</summary>
    private static readonly TimeSpan UnlockBeforeDropWait = TimeSpan.FromSeconds(1);

    /// <summary>How long <see cref="WallMessage.IsBack"/> shows.</summary>
    private static readonly TimeSpan BackMessageTime = TimeSpan.FromSeconds(6);

    private readonly IRoomStore _store;
    private readonly IDiscovery _discovery;
    private readonly IBroadcastController _broadcast;
    private readonly IRoomConnections _connections;
    private readonly IPairingClient _pairing;
    private readonly IWallSettings _settings;
    private readonly RoomUpdate? _update;
    private readonly Func<DateTimeOffset> _now;
    private readonly Action<Action> _runOnUiThread;
    private readonly Func<string, bool> _isThisPc;

    private readonly PresenceTracker _presence = new(PresenceTimeout);
    private readonly List<RoomMember> _members = [];
    private readonly HashSet<string> _sendingTo = new(StringComparer.Ordinal);
    private readonly HashSet<string> _stoppedByPresenter = new(StringComparer.Ordinal);
    private readonly HashSet<string> _rejoining = new(StringComparer.Ordinal);

    // PCs reported lost while a start was still connecting: not receiving when it returns, whatever it says.
    private readonly HashSet<string> _lostWhileStarting = new(StringComparer.Ordinal);

    // Where each member last announced itself from: where it is dialled next. Anyone on the network can send an
    // announcement, so this is kept in memory only; the room file gets an address once a connection worked there.
    private readonly Dictionary<string, (string Address, int Port)> _announcedAt = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DateTimeOffset> _rejoinTriedAt = new(StringComparer.Ordinal);

    // The newest picture each PC sent on its current connection, whatever its tile shows at the moment: on air, the first
    // picture of a rejoined connection arrives while the tile still reads Reconnecting, and the agent sends the next one
    // only when its screen changes.
    private readonly Dictionary<string, byte[]> _pictures = new(StringComparer.Ordinal);

    // The PCs that reported their screen locked on their current connection.
    private readonly HashSet<string> _locked = new(StringComparer.Ordinal);

    // Each PC a Lock or Unlock went to and has not reported back: the state wanted, and when to give up waiting.
    private readonly Dictionary<string, (bool Locked, DateTimeOffset Deadline)> _lockAsked = new(StringComparer.Ordinal);
    private List<string> _didNotLock = [];
    private List<string> _didNotUnlock = [];

    // Each PC a Shut down or Restart went to and has not answered: the order, and when to give up waiting.
    private readonly Dictionary<string, (PowerAction Action, DateTimeOffset Deadline)> _powerAsked = new(StringComparer.Ordinal);

    // The PCs that said yes to a Shut down or Restart, and until when at most: offline to the wall, and not dialled, until
    // they stop announcing themselves. Windows can take a few seconds to end the agent, which announces until then.
    private readonly Dictionary<string, DateTimeOffset> _goingDown = new(StringComparer.Ordinal);
    private List<string> _didNotShutDown = [];
    private List<string> _didNotRestart = [];

    // Each PC a website went to and has not answered, and when to give up waiting; and the PCs that did not open it.
    private readonly Dictionary<string, DateTimeOffset> _websiteAsked = new(StringComparer.Ordinal);
    private List<string> _didNotOpen = [];

    // Cancelled when the broadcast ends, so a PC still connecting is let go instead of being left waiting for a picture.
    private CancellationTokenSource _rejoins = new();

    // The PC the "is back" message is about; the message shows only while that PC is being sent to.
    private string? _backId;
    private WallMessage? _backMessage;
    private DateTimeOffset _backUntil;

    private bool _active;
    private bool _starting;
    private bool _onAir;
    private bool _onAirShown;
    private DateTimeOffset _startedAt;
    private bool _roomUnreadable;
    private bool _saveFailed;
    private bool _broadcastStopped;

    private QualityPreset _selectedPreset;
    private Sharpness _sharpness;

    private IReadOnlyList<WallPill> _pills = [];
    private string _barLine1 = string.Empty;
    private string _barLine2 = string.Empty;
    private string _elapsedText = string.Empty;
    private bool _canStart;
    private bool _canChooseQuality;
    private WallMessage? _message;
    private IReadOnlyList<SharpnessChoice> _sharpnessChoices = [];
    private SharpnessChoice _selectedSharpness = null!;
    private string _qualityButtonText = string.Empty;
    private string _qualityPickerName = string.Empty;
    private string _networkLoadText = string.Empty;
    // The PC being viewed or controlled, from the moment its start is asked for until the session ends.
    private string? _controlledId;

    // Whether the session on _controlledId is only viewing, with no control asked for: its tile looks as usual, and a
    // lock leaves the session on.
    private bool _viewOnly;

    // What the bar says off air about the last control that did not start or was lost; empty until the next start, lock or unlock.
    private string _controlLine = string.Empty;
    private bool _canLock;
    private bool _lockButtonUnlocks;
    private string _lockPanelTitle = string.Empty;
    private string _lockPanelOfflineLine = string.Empty;
    private bool _canPower;
    private bool _canUpdate;
    private bool _isUpdating;
    private double _updateProgress;
    private string _shutDownMenuText = string.Empty;
    private string _restartMenuText = string.Empty;
    private bool _canOpenWebsite;
    private string _websitePanelTitle = string.Empty;
    private string _websitePanelOfflineLine = string.Empty;

    public RoomWallViewModel(
        IRoomStore store,
        IDiscovery discovery,
        IBroadcastController broadcast,
        IRoomConnections connections,
        IPairingClient pairing,
        IWallSettings settings,
        Func<DateTimeOffset> now,
        Action<Action> runOnUiThread,
        Func<string, bool>? isThisPc = null,
        RoomUpdate? update = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(discovery);
        ArgumentNullException.ThrowIfNull(broadcast);
        ArgumentNullException.ThrowIfNull(connections);
        ArgumentNullException.ThrowIfNull(pairing);
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(now);
        ArgumentNullException.ThrowIfNull(runOnUiThread);

        _store = store;
        _discovery = discovery;
        _broadcast = broadcast;
        _connections = connections;
        _pairing = pairing;
        _settings = settings;
        _now = now;
        _runOnUiThread = runOnUiThread;
        _isThisPc = isThisPc ?? (_ => false);
        _update = update;

        _selectedPreset = QualityPreset.All.FirstOrDefault(p => p.Label == settings.QualityLabel) ?? QualityPreset.Default;
        _sharpness = Enum.TryParse<Sharpness>(settings.SharpnessName, out var remembered) && Enum.IsDefined(remembered)
            ? remembered
            : VideoBitrate.DefaultSharpness;

        Refresh();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>
    /// Raised when the viewed or controlled PC's session must end (its connection ended, it is being locked while
    /// controlled, shut down or removed, or another PC is to be viewed or controlled). The view model has already let
    /// the session go; the page only ends it.
    /// </summary>
    public event Action? ControlMustEnd;

    public ObservableCollection<PcTile> Tiles { get; } = [];

    public IReadOnlyList<WallPill> Pills => _pills;

    public bool IsOnAir => _onAir;

    public bool IsEmptyRoom => Tiles.Count == 0;

    public bool CanStart => _canStart;

    /// <summary>The name of the PC being viewed or controlled; null when none is.</summary>
    public string? ControlledName => Tiles.FirstOrDefault(t => t.DeviceId == _controlledId)?.Name;

    public string BarLine1 => _barLine1;

    public string BarLine2 => _barLine2;

    /// <summary>The broadcast's running time; empty off air.</summary>
    public string ElapsedText => _elapsedText;

    public IReadOnlyList<QualityPreset> Presets => QualityPreset.All;

    /// <summary>Ignored on air and while there is no hardware encoder.</summary>
    public QualityPreset SelectedPreset
    {
        get => _selectedPreset;
        set
        {
            if (!_canChooseQuality || value is null || value == _selectedPreset)
            {
                return;
            }

            _selectedPreset = value;
            _settings.QualityLabel = value.Label;
            Raise();
            Refresh();
        }
    }

    public bool CanChooseQuality => _canChooseQuality;

    /// <summary>Light, Standard, Sharp, each with the rate it gives for <see cref="SelectedPreset"/> on this PC.</summary>
    public IReadOnlyList<SharpnessChoice> SharpnessChoices => _sharpnessChoices;

    /// <summary>Ignored on air.</summary>
    public SharpnessChoice SelectedSharpness
    {
        get => _selectedSharpness;
        set
        {
            if (_onAir || _starting || value is null || value.Value == _sharpness)
            {
                return;
            }

            _sharpness = value.Value;
            _settings.SharpnessName = value.Value.ToString();
            Refresh();
        }
    }

    /// <summary>The picker's button: quality and rate together.</summary>
    public string QualityButtonText => _qualityButtonText;

    /// <summary>What a screen reader says for the picker: <c>Quality, {QualityButtonText}</c>.</summary>
    public string QualityPickerName => _qualityPickerName;

    /// <summary>What the broadcast costs the network for the PCs selected and online.</summary>
    public string NetworkLoadText => _networkLoadText;

    /// <summary>Whether the Lock button is enabled: off air, with a ticked PC online.</summary>
    public bool CanLock => _canLock;

    /// <summary>Whether every ticked online PC is locked, so the button unlocks them at once instead of opening the panel.</summary>
    public bool LockButtonUnlocks => _lockButtonUnlocks;

    public string LockButtonText => _lockButtonUnlocks ? Strings.Room_Unlock : Strings.Room_Lock;

    /// <summary>The panel's title, counting the ticked online PCs that are not locked.</summary>
    public string LockPanelTitle => _lockPanelTitle;

    /// <summary>
    /// Says the offline PCs that kept their tick will not be locked; empty when none did. Their tiles show no tick
    /// while offline.
    /// </summary>
    public string LockPanelOfflineLine => _lockPanelOfflineLine;

    /// <summary>Whether the power button is enabled: off air, with a ticked PC online.</summary>
    public bool CanPower => _canPower;

    /// <summary>The power menu's lines, counting the ticked online PCs.</summary>
    public string ShutDownMenuText => _shutDownMenuText;

    public string RestartMenuText => _restartMenuText;

    /// <summary>What a Shut down or Restart asks before it goes: the ticked online PC's name, or how many there are.</summary>
    public string PowerConfirmTitle(PowerAction action) => WallText.PowerConfirmTitle(action, TickedOnline().Select(m => m.DisplayName).ToList());

    /// <summary>The confirmation's warning that unsaved work on the ticked online PCs will be lost.</summary>
    public string PowerConfirmText => WallText.PowerConfirmText(TickedOnline().Count);

    /// <summary>Whether Website… is enabled: with a ticked PC online, on air too, and no update running.</summary>
    public bool CanOpenWebsite => _canOpenWebsite;

    /// <summary>The website panel's title, counting the ticked online PCs.</summary>
    public string WebsitePanelTitle => _websitePanelTitle;

    /// <summary>Says the offline PCs that kept their tick will not open the page; empty when none did.</summary>
    public string WebsitePanelOfflineLine => _websitePanelOfflineLine;

    public WallMessage? Message => _message;

    // The bar binds these, never Message itself: a binding through a null object is never re-evaluated.

    public bool IsMessageOpen => _message is not null;

    public string MessageTitle => _message?.Title ?? string.Empty;

    public string MessageText => _message?.Text ?? string.Empty;

    public string MessageActionLabel => _message?.ActionLabel ?? string.Empty;

    public bool HasMessageAction => _message?.ActionLabel is not null;

    /// <summary><see cref="WallMessageKind.Info"/> when there is no message.</summary>
    public WallMessageKind MessageKind => _message?.Kind ?? WallMessageKind.Info;

    /// <summary>True when the bar's button starts the update rather than opening Set up devices.</summary>
    public bool MessageActionUpdates => _message?.ActionUpdates == true;

    /// <summary>
    /// The bar offers an update and the room is idle: off air, nothing viewed or controlled, no PC locked, no update
    /// running. The page also keeps it unavailable while files are being sent.
    /// </summary>
    public bool CanUpdate => _canUpdate;

    /// <summary>An update is running: the broadcast, lock, power, view and control are unavailable until it is over.</summary>
    public bool IsUpdating => _isUpdating;

    /// <summary>0 to 100 over the PCs being updated, for the bar's progress bar; 0 when no PC is being updated.</summary>
    public double UpdateProgress => _updateProgress;

    /// <summary>The bar's Update button; see <see cref="RoomUpdate.UpdateAsync"/>.</summary>
    public Task UpdateAsync() => _update?.UpdateAsync() ?? Task.CompletedTask;

    /// <summary>Page shown: start listening, read the room. Never throws.</summary>
    public void Activate()
    {
        if (!_active)
        {
            _active = true;
            _discovery.Seen += OnSeenAnyThread;
            _broadcast.ClientLost += OnClientLostAnyThread;
            _broadcast.BroadcastFailed += OnBroadcastFailedAnyThread;
            _connections.PictureArrived += OnPictureAnyThread;
            _connections.Ended += OnEndedAnyThread;
            _connections.LockReported += OnLockReportedAnyThread;
            _connections.PowerAnswered += OnPowerAnsweredAnyThread;
            _connections.WebsiteAnswered += OnWebsiteAnsweredAnyThread;
            if (_update is not null)
            {
                _update.Changed += Refresh;
            }
        }

        try
        {
            _discovery.Start();
        }
        catch (Exception)
        {
            // Every PC then reads Offline; Set up devices says why.
        }

        LoadRoom();
        Refresh();
    }

    public async Task StartAsync()
    {
        if (!_canStart)
        {
            return;
        }

        var now = _now();
        var targets = _members.Where(m => m.Selected && IsOnline(m.DeviceId, now)).Select(AsDialled).ToList();

        _starting = true;
        _lostWhileStarting.Clear();
        _broadcastStopped = false;
        Refresh();

        IReadOnlyCollection<string> unreachable;
        try
        {
            unreachable = await _broadcast
                .StartAsync(targets, _selectedPreset, _sharpness, CancellationToken.None)
                .ConfigureAwait(true);
        }
        catch (Exception)
        {
            // No capture device, or the encoder could not be built: the wall stays off air and says so.
            _starting = false;
            _broadcastStopped = true;
            Refresh();
            return;
        }

        _starting = false;
        _onAir = true;
        _startedAt = _now();
        _sendingTo.Clear();
        _stoppedByPresenter.Clear();
        foreach (var target in targets)
        {
            if (unreachable.Contains(target.DeviceId) || _lostWhileStarting.Contains(target.DeviceId))
            {
                continue;
            }

            // Removed from the room while the start was connecting, here or on Set up devices (which takes
            // its pin away before the wall reads the room again): it is not sent the picture.
            if (MemberOf(target.DeviceId) is null || !_pairing.IsTrusted(target.DeviceId))
            {
                _broadcast.StopSendingTo(target.DeviceId);
                continue;
            }

            _sendingTo.Add(target.DeviceId);
        }

        RememberAddresses(StoredRoom(), targets.Where(t => _sendingTo.Contains(t.DeviceId)));

        foreach (var tile in Tiles)
        {
            tile.Drops.Reset();
            tile.FramesDropped = 0;
            tile.FramesOffered = 0;
        }

        Refresh();
    }

    public void Stop()
    {
        if (!_onAir)
        {
            return;
        }

        _broadcast.Stop();
        EndBroadcast();
        Refresh();
    }

    public void ToggleSelected(PcTile tile)
    {
        ArgumentNullException.ThrowIfNull(tile);
        if (!tile.CanSelect || MemberOf(tile.DeviceId) is not { } member)
        {
            return;
        }

        SetFlags([member], !member.Selected);
    }

    /// <summary>
    /// Locks the ticked online PCs that are not locked, showing <paramref name="message"/> cleaned by
    /// <see cref="LockLimits.Clean"/>. Does nothing while <see cref="CanLock"/> is false or when every such PC is
    /// already locked. A PC that has not reported locked 5 s later is named in the bar.
    /// </summary>
    public void Lock(string message)
    {
        ArgumentNullException.ThrowIfNull(message);
        var targets = TickedOnline().Where(m => !_locked.Contains(m.DeviceId)).ToList();
        if (!_canLock || targets.Count == 0)
        {
            return;
        }

        if (!_viewOnly && targets.Any(m => m.DeviceId == _controlledId))
        {
            ControlMustEnd?.Invoke();
            ClearControl();
        }

        var text = LockLimits.Clean(message);
        AskForLock(targets, locked: true, send: id => _connections.Lock(id, text));
    }

    /// <summary>The ticked online PCs a Shut down or Restart would go to now, to read as the confirmation opens.</summary>
    public IReadOnlyList<string> PowerTargets() => TickedOnline().Select(m => m.DeviceId).ToList();

    /// <summary>
    /// Orders the <paramref name="confirmed"/> PCs (from <see cref="PowerTargets"/>) that are still ticked and online to
    /// shut down or restart; a PC that came online since is left alone. Does nothing while <see cref="CanPower"/> is false.
    /// Control of one of them ends first. A PC that says yes reads Offline at once; one that says no, or has not answered
    /// 5 s later, is named in the bar until the next order.
    /// </summary>
    public void Power(PowerAction action, IReadOnlyCollection<string> confirmed)
    {
        ArgumentNullException.ThrowIfNull(confirmed);
        var targets = TickedOnline().Where(m => confirmed.Contains(m.DeviceId)).ToList();
        if (!_canPower || targets.Count == 0)
        {
            return;
        }

        if (targets.Any(m => m.DeviceId == _controlledId))
        {
            ControlMustEnd?.Invoke();
            ClearControl();
        }

        _controlLine = string.Empty;
        _didNotShutDown = [];
        _didNotRestart = [];
        var deadline = _now() + PowerAnswerWait;
        foreach (var target in targets)
        {
            _powerAsked[target.DeviceId] = (action, deadline);
            _connections.Power(target.DeviceId, action);
        }

        Refresh();
    }

    /// <summary>
    /// Orders the ticked online PCs to open <paramref name="typed"/> as <see cref="WebAddress.FromTyped"/> reads it, on air
    /// and on locked PCs too. Returns false, sending nothing, when that is not a web address; true otherwise, even when
    /// <see cref="CanOpenWebsite"/> is false and nothing goes. A PC that says no, or has not answered 10 s later, is named
    /// in the bar until the next website.
    /// </summary>
    public bool OpenWebsite(string typed)
    {
        ArgumentNullException.ThrowIfNull(typed);
        if (WebAddress.FromTyped(typed) is not { } address)
        {
            return false;
        }

        var targets = TickedOnline();
        if (!_canOpenWebsite || targets.Count == 0)
        {
            return true;
        }

        _controlLine = string.Empty;
        _didNotOpen = [];
        var deadline = _now() + WebsiteAnswerWait;
        foreach (var target in targets)
        {
            _websiteAsked[target.DeviceId] = deadline;
            _connections.OpenWebsite(target.DeviceId, address);
        }

        Refresh();
        return true;
    }

    /// <summary>
    /// Unlocks the ticked online PCs. Does nothing unless <see cref="LockButtonUnlocks"/>. A PC that has not
    /// reported unlocked 5 s later is named in the bar.
    /// </summary>
    public void Unlock()
    {
        var targets = TickedOnline();
        if (!_lockButtonUnlocks || targets.Count == 0)
        {
            return;
        }

        AskForLock(targets, locked: false, send: id => _ = _connections.UnlockAsync(id));
    }

    /// <summary>
    /// Starts a session on the PC for control: the session opens viewing, and the caller sends
    /// <see cref="TakeControl"/> on it at once. Null, with the failure in the bar, when the PC cannot be controlled or
    /// the session did not start; null, unchanged, when the PC already has a session (see <see cref="IsViewing"/>);
    /// null, with the session disposed, when it ended while it started (the PC locked, removed or lost). A session on
    /// another PC ends first.
    /// </summary>
    public Task<IControlSession?> StartControlAsync(PcTile tile) => StartSessionAsync(tile, viewOnly: false);

    /// <summary>
    /// Starts viewing the PC, which shows nothing on it, as <see cref="StartControlAsync"/> starts a session for control.
    /// <see cref="TakingControl"/> follows if the person takes control from the view.
    /// </summary>
    public Task<IControlSession?> StartViewingAsync(PcTile tile) => StartSessionAsync(tile, viewOnly: true);

    /// <summary>Whether the PC is being viewed, with no control asked for.</summary>
    public bool IsViewing(PcTile tile)
    {
        ArgumentNullException.ThrowIfNull(tile);
        return _viewOnly && tile.DeviceId == _controlledId;
    }

    /// <summary>
    /// Control of the viewed PC has been asked for: from now its tile shows control, and a lock ends the session first,
    /// as for a PC under control. A refusal comes back through <see cref="ControlEnded"/>. Ignored for any other PC.
    /// </summary>
    public void TakingControl(string deviceId)
    {
        if (deviceId != _controlledId)
        {
            return;
        }

        _viewOnly = false;
        Refresh();
    }

    private async Task<IControlSession?> StartSessionAsync(PcTile tile, bool viewOnly)
    {
        ArgumentNullException.ThrowIfNull(tile);
        if (!tile.CanControl || tile.DeviceId == _controlledId)
        {
            return null;
        }

        if (_controlledId is not null)
        {
            ControlMustEnd?.Invoke();
            ClearControl();
        }

        _controlledId = tile.DeviceId;
        _viewOnly = viewOnly;
        _controlLine = string.Empty;
        Refresh();

        IControlSession? session;
        try
        {
            session = await _connections.StartViewingAsync(tile.DeviceId).ConfigureAwait(true);
        }
        catch (Exception)
        {
            session = null;
        }

        if (session is not null && _controlledId != tile.DeviceId)
        {
            await session.DisposeAsync().ConfigureAwait(true);
            return null;
        }

        if (session is null && _controlledId == tile.DeviceId)
        {
            _controlledId = null;
            _viewOnly = false;
            _controlLine = viewOnly ? WallText.CouldNotViewLine(tile.Name) : WallText.CouldNotControlLine(tile.Name);
            Refresh();
        }

        return session;
    }

    /// <summary>
    /// The session on <paramref name="deviceId"/> has ended, as asked by <see cref="ControlMustEnd"/> or by the person.
    /// When it was lost, or control was refused, the bar says so. Ignored when that PC is not the one viewed or
    /// controlled, as when a window already replaced by a later session reports in late.
    /// </summary>
    public void ControlEnded(string deviceId, ControlEnd how)
    {
        if (deviceId != _controlledId)
        {
            return;
        }

        var line = ControlledName is { } name ? EndLine(name, how) : string.Empty;
        ClearControl();
        _controlLine = line;
        Refresh();
    }

    private string EndLine(string name, ControlEnd how) => how switch
    {
        ControlEnd.Lost => _viewOnly ? WallText.ViewLostLine(name) : WallText.ControlLostLine(name),
        ControlEnd.Refused => WallText.CouldNotControlLine(name),
        _ => string.Empty,
    };

    /// <summary>Forgets the viewed or controlled PC; its tile shows the newest picture received meanwhile.</summary>
    private void ClearControl()
    {
        if (Tiles.FirstOrDefault(t => t.DeviceId == _controlledId) is { } tile && _pictures.TryGetValue(tile.DeviceId, out var picture))
        {
            tile.ShowPicture(picture);
        }

        _controlledId = null;
        _viewOnly = false;
        _controlLine = string.Empty;
    }

    private void AskForLock(List<RoomMember> targets, bool locked, Action<string> send)
    {
        _controlLine = string.Empty;
        _didNotLock = [];
        _didNotUnlock = [];
        var deadline = _now() + LockReportWait;
        foreach (var target in targets)
        {
            _lockAsked[target.DeviceId] = (locked, deadline);
            send(target.DeviceId);
        }

        Refresh();
    }

    private List<RoomMember> TickedOnline()
    {
        var now = _now();
        return _members.Where(m => m.Selected && IsOnline(m.DeviceId, now)).ToList();
    }

    /// <summary>
    /// The PCs a send can go to. Off air, <see cref="SendTargets.Selected"/> is the selected PCs that are online; on air, the
    /// PCs the broadcast is going to. <see cref="SendTargets.All"/> is every PC in the room. A PC is online when it was seen
    /// recently or, on air, is being sent to, as its tile reads. Each carries the address it last announced from, as a
    /// broadcast start does.
    /// </summary>
    public SendTargets SendTargets()
    {
        var now = _now();
        var all = _members
            .Select(m => new SendTarget(AsDialled(m), m.DisplayName, _sendingTo.Contains(m.DeviceId) || IsOnline(m.DeviceId, now)))
            .ToList();
        var selected = all.Where(t => _onAir ? _sendingTo.Contains(t.Member.DeviceId) : t.Member.Selected && t.Online).ToList();
        return new SendTargets(selected, all);
    }

    /// <summary>Selects every online PC; offline ones keep their flag.</summary>
    public void SelectAll() => SetFlags(OnlineMembers(), selected: true);

    /// <summary>Clears every online PC; offline ones keep their flag.</summary>
    public void ClearSelection() => SetFlags(OnlineMembers(), selected: false);

    /// <summary>
    /// Takes the PC out of this broadcast, receiving or still reconnecting, and it is not rejoined;
    /// it stays paired and keeps its flag for the next one.
    /// </summary>
    public void StopSendingTo(PcTile tile)
    {
        ArgumentNullException.ThrowIfNull(tile);
        if (!_onAir || !_stoppedByPresenter.Add(tile.DeviceId))
        {
            return;
        }

        if (_sendingTo.Remove(tile.DeviceId))
        {
            _broadcast.StopSendingTo(tile.DeviceId);
        }

        Refresh();
    }

    /// <summary>Trims; ignores an empty name; cuts to 64 characters; saves. A failed save changes nothing.</summary>
    public void Rename(PcTile tile, string newName)
    {
        ArgumentNullException.ThrowIfNull(tile);
        if (RoomMember.CleanName(newName) is not { } name)
        {
            return;
        }

        var index = _members.FindIndex(m => m.DeviceId == tile.DeviceId);
        if (index < 0 || name == _members[index].DisplayName)
        {
            return;
        }

        var before = _members[index];
        _members[index] = before with { DisplayName = name };
        if (TrySave())
        {
            tile.Name = name;
        }
        else
        {
            _members[index] = before;
        }

        Refresh();
    }

    /// <summary>
    /// Takes the PC out of the room and forgets its certificate on this machine. On air it stops
    /// sending to it first. A failed save changes nothing.
    /// </summary>
    public void Remove(PcTile tile)
    {
        ArgumentNullException.ThrowIfNull(tile);
        var index = _members.FindIndex(m => m.DeviceId == tile.DeviceId);
        if (index < 0)
        {
            return;
        }

        var member = _members[index];
        _members.RemoveAt(index);
        if (!TrySave())
        {
            _members.Insert(index, member);
            Refresh();
            return;
        }

        if (_sendingTo.Remove(tile.DeviceId))
        {
            _broadcast.StopSendingTo(tile.DeviceId);
        }

        _stoppedByPresenter.Remove(tile.DeviceId);
        _pictures.Remove(tile.DeviceId);

        try
        {
            _pairing.Unpair(tile.DeviceId);
        }
        catch (Exception)
        {
            // The pin could not be written away. The room no longer lists the PC; a pin without a
            // member is harmless, but the person should know a save failed.
            _saveFailed = true;
        }

        LetGo(tile.DeviceId);
        Tiles.Remove(tile);
        Raise(nameof(IsEmptyRoom));
        Refresh();
    }

    /// <summary>
    /// Once a second from the page's timer: keeps a connection wanted for every online PC; on air, starts joining each PC the broadcast wants and
    /// is not sending to (lost, unreachable or offline at the start) that is online now; then reads
    /// presence and the broadcast's counters and recomputes every state and text.
    /// </summary>
    public void Tick()
    {
        var now = _now();

        foreach (var (id, until) in _goingDown.ToList())
        {
            if (!_presence.IsOnline(id, now) || now >= until)
            {
                _goingDown.Remove(id);
            }
        }

        // Every online PC has a standing connection: its screen pictures come on it, and a broadcast uses it.
        foreach (var member in _members.Where(m => IsOnline(m.DeviceId, now)))
        {
            _connections.Want(AsDialled(member));
        }

        foreach (var member in _members.Where(m => IsWanted(m) && !_sendingTo.Contains(m.DeviceId)).ToList())
        {
            if (IsOnline(member.DeviceId, now)
                && !_rejoining.Contains(member.DeviceId)
                && !(_rejoinTriedAt.TryGetValue(member.DeviceId, out var triedAt) && now - triedAt < RejoinInterval))
            {
                _ = RejoinAsync(AsDialled(member), now);
            }
        }

        Refresh();
    }

    /// <summary>One attempt to bring a PC into the running broadcast. Never throws.</summary>
    private async Task RejoinAsync(RoomMember member, DateTimeOffset now)
    {
        var id = member.DeviceId;
        _rejoining.Add(id);
        _rejoinTriedAt[id] = now;

        bool joined;
        try
        {
            joined = await _broadcast.AddAsync(member, _rejoins.Token).ConfigureAwait(true);
        }
        catch (Exception)
        {
            // Not reached, or the broadcast ended meanwhile: like any failed attempt, tried again later.
            joined = false;
        }

        _rejoining.Remove(id);
        if (!joined)
        {
            return;
        }

        // The broadcast ended, or the PC was stopped or removed, while it was connecting: it is not sent the
        // picture. Removed includes removed on Set up devices, which takes its pin away before the wall reads
        // the room again.
        if (!IsWanted(MemberOf(id)) || !_pairing.IsTrusted(id))
        {
            _broadcast.StopSendingTo(id);
            return;
        }

        _sendingTo.Add(id);
        RememberAddresses(StoredRoom(), [member]);
        var tile = TileOf(id);
        tile.Drops.Reset();
        _backId = id;
        _backMessage = WallMessage.IsBack(tile.Name);
        _backUntil = _now() + BackMessageTime;
        Refresh();
    }

    private void LoadRoom()
    {
        IReadOnlyList<RoomMember> loaded;
        try
        {
            loaded = _store.Load();
            _roomUnreadable = false;
        }
        catch (Exception)
        {
            // A room that could not be read is not a room that was emptied: the wall keeps what it
            // has (and keeps sending), and says so.
            _roomUnreadable = true;
            return;
        }

        _members.Clear();
        _members.AddRange(loaded);

        // The tiles follow the room, which Set up devices may have changed meanwhile: a PC removed
        // there while on air is no longer sent to, and existing tiles keep their drop history.
        var existing = Tiles.ToDictionary(t => t.DeviceId, StringComparer.Ordinal);
        foreach (var gone in existing.Keys.Where(id => !_members.Any(m => m.DeviceId == id)))
        {
            if (_sendingTo.Remove(gone))
            {
                _broadcast.StopSendingTo(gone);
            }

            _stoppedByPresenter.Remove(gone);
            _pictures.Remove(gone);
            LetGo(gone);
        }

        Tiles.Clear();
        foreach (var member in _members)
        {
            if (existing.TryGetValue(member.DeviceId, out var tile))
            {
                tile.Name = member.DisplayName;
                tile.Address = member.LastAddress;
            }
            else
            {
                tile = new PcTile(member, DropWindow);
            }

            Tiles.Add(tile);
        }

        Raise(nameof(IsEmptyRoom));
    }

    private void OnSeenAnyThread(AgentPc pc) => _runOnUiThread(() => OnSeen(pc));

    private void OnLockReportedAnyThread(string deviceId, bool locked) => _runOnUiThread(() => OnLockReported(deviceId, locked));

    private void OnPowerAnsweredAnyThread(string deviceId, bool accepted) => _runOnUiThread(() => OnPowerAnswered(deviceId, accepted));

    private void OnWebsiteAnsweredAnyThread(string deviceId, bool opened) => _runOnUiThread(() => OnWebsiteAnswered(deviceId, opened));

    private void OnPictureAnyThread(string deviceId, byte[] picture) => _runOnUiThread(() => OnPicture(deviceId, picture));

    private void OnEndedAnyThread(string deviceId) => _runOnUiThread(() => OnEnded(deviceId));

    private void OnLockReported(string deviceId, bool locked)
    {
        if (locked)
        {
            _locked.Add(deviceId);
        }
        else
        {
            _locked.Remove(deviceId);
        }

        Refresh();
    }

    /// <summary>
    /// A yes takes the PC offline at once, even after its name went to the bar: the connection is dropped (never through
    /// <see cref="LetGo"/>, which would unlock a locked PC first). A no in time names the PC; a late no is named already.
    /// </summary>
    private void OnPowerAnswered(string deviceId, bool accepted)
    {
        var asked = _powerAsked.Remove(deviceId, out var ask);
        if (Tiles.FirstOrDefault(t => t.DeviceId == deviceId) is not { } tile)
        {
            return;
        }

        if (accepted)
        {
            _didNotShutDown.Remove(tile.Name);
            _didNotRestart.Remove(tile.Name);
            _goingDown[deviceId] = _now() + GoingDownWait;
            _connections.Drop(deviceId);
        }
        else if (asked)
        {
            (ask.Action == PowerAction.Restart ? _didNotRestart : _didNotShutDown).Add(tile.Name);
        }

        Refresh();
    }

    /// <summary>A no in time names the PC; a yes, even a late one, takes its name off the bar.</summary>
    private void OnWebsiteAnswered(string deviceId, bool opened)
    {
        var asked = _websiteAsked.Remove(deviceId);
        if (Tiles.FirstOrDefault(t => t.DeviceId == deviceId) is not { } tile)
        {
            return;
        }

        if (opened)
        {
            _didNotOpen.Remove(tile.Name);
        }
        else if (asked)
        {
            _didNotOpen.Add(tile.Name);
        }

        Refresh();
    }

    /// <summary>
    /// Forgets the PC's lock and closes its connection. A locked PC is sent an unlock first, waited for at most
    /// <see cref="UnlockBeforeDropWait"/>, so it is not left locked with no console to unlock it.
    /// </summary>
    private void LetGo(string deviceId)
    {
        if (deviceId == _controlledId)
        {
            ControlMustEnd?.Invoke();
            _controlledId = null;
            _viewOnly = false;
        }

        _lockAsked.Remove(deviceId);
        if (_locked.Remove(deviceId))
        {
            _ = UnlockThenDropAsync(deviceId);
        }
        else
        {
            _connections.Drop(deviceId);
        }
    }

    private async Task UnlockThenDropAsync(string deviceId)
    {
        try
        {
            await _connections.UnlockAsync(deviceId).WaitAsync(UnlockBeforeDropWait).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The PC stays locked until it is unlocked some other way; the connection goes either way.
        }

        _connections.Drop(deviceId);
    }

    private void OnEnded(string deviceId)
    {
        _locked.Remove(deviceId);
        _lockAsked.Remove(deviceId);

        // A PC being updated drops off while its agent restarts; its tile keeps the last picture under the Updating ring.
        if (_update?.IsUpdating(deviceId) != true)
        {
            _pictures.Remove(deviceId);
            Tiles.FirstOrDefault(t => t.DeviceId == deviceId)?.ClearPicture();
        }
        if (deviceId == _controlledId)
        {
            // Set here, not left to ControlEnded: the window cannot always tell a lost connection from an end it was asked for.
            var line = ControlledName is { } name ? EndLine(name, ControlEnd.Lost) : string.Empty;
            ControlMustEnd?.Invoke();
            ClearControl();
            _controlLine = line;
            Refresh();
        }
    }

    /// <summary>
    /// A PC that is offline or reconnecting shows the hatch, so its picture is only remembered then;
    /// <see cref="Refresh"/> shows it once the PC is back.
    /// </summary>
    private void OnPicture(string deviceId, byte[] picture)
    {
        if (Tiles.FirstOrDefault(t => t.DeviceId == deviceId) is not { } tile)
        {
            return;
        }

        _pictures[deviceId] = picture;
        if (tile.State is not (PcTileState.Offline or PcTileState.Reconnecting or PcTileState.Locked or PcTileState.Controlled))
        {
            tile.ShowPicture(picture);
        }
    }

    private void OnClientLostAnyThread(string deviceId) => _runOnUiThread(() => OnClientLost(deviceId));

    private void OnBroadcastFailedAnyThread() => _runOnUiThread(OnBroadcastFailed);

    private void OnSeen(AgentPc pc)
    {
        // Nothing is kept for a PC that is not in this room, and nothing is saved here: see _announcedAt.
        if (MemberOf(pc.DeviceId) is null)
        {
            return;
        }

        _presence.Seen(pc.DeviceId, _now());
        _announcedAt[pc.DeviceId] = (pc.Address, pc.Port);
    }

    /// <summary>The member with the address it last announced itself from, which is where the broadcast dials it.</summary>
    private RoomMember AsDialled(RoomMember member) =>
        _announcedAt.TryGetValue(member.DeviceId, out var at)
            ? member with { LastAddress = at.Address, Port = at.Port }
            : member;

    /// <summary>
    /// The room as the store holds it now: Set up devices may have changed it since the wall read it.
    /// Null when it cannot be read.
    /// </summary>
    private List<RoomMember>? StoredRoom()
    {
        try
        {
            return _store.Load().ToList();
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>
    /// A connection to each of these PCs, pinned to it, just worked at the address it carries: that
    /// is the address the room remembers. Written into <paramref name="stored"/>, the room as the
    /// store holds it, and nothing else in it is touched: the wall's own copy may be older. One save,
    /// only if an address differs; a PC no longer in the stored room is not written back.
    /// </summary>
    private void RememberAddresses(List<RoomMember>? stored, IEnumerable<RoomMember> reached)
    {
        if (stored is null)
        {
            return;
        }

        var changed = new List<RoomMember>();
        foreach (var pc in reached)
        {
            var index = stored.FindIndex(m => m.DeviceId == pc.DeviceId);
            if (index >= 0 && (stored[index].LastAddress != pc.LastAddress || stored[index].Port != pc.Port))
            {
                stored[index] = stored[index] with { LastAddress = pc.LastAddress, Port = pc.Port };
                changed.Add(pc);
            }
        }

        if (changed.Count == 0)
        {
            return;
        }

        try
        {
            _store.Save(stored);
            _saveFailed = false;
        }
        catch (Exception)
        {
            _saveFailed = true;
            return;
        }

        // The wall's copy follows for these PCs, so what it shows and what it saves later agree with the file.
        foreach (var pc in changed)
        {
            var index = _members.FindIndex(m => m.DeviceId == pc.DeviceId);
            if (index >= 0)
            {
                _members[index] = _members[index] with { LastAddress = pc.LastAddress, Port = pc.Port };
                TileOf(pc.DeviceId).Address = pc.LastAddress;
            }
        }
    }

    private void OnClientLost(string deviceId)
    {
        if (_starting)
        {
            _lostWhileStarting.Add(deviceId);
        }
        else if (_onAir && _sendingTo.Remove(deviceId))
        {
            Refresh();
        }
    }

    private void OnBroadcastFailed()
    {
        if (!_onAir)
        {
            return;
        }

        EndBroadcast();
        _broadcastStopped = true;
        Refresh();
    }

    private void EndBroadcast()
    {
        _onAir = false;
        _sendingTo.Clear();
        _stoppedByPresenter.Clear();
        _backId = null;

        // The next broadcast's source first; the callbacks of the ended one run on the pool, and nothing they throw comes back here.
        var ended = _rejoins;
        _rejoins = new CancellationTokenSource();
        _ = ended.CancelAsync();
    }

    /// <summary>Seen recently, and not a PC that said yes to a Shut down or Restart.</summary>
    private bool IsOnline(string deviceId, DateTimeOffset now) => _presence.IsOnline(deviceId, now) && !_goingDown.ContainsKey(deviceId);

    private List<RoomMember> OnlineMembers()
    {
        var now = _now();
        return _members.Where(m => IsOnline(m.DeviceId, now)).ToList();
    }

    /// <summary>Sets the remembered flag of each member and saves once. Off air only; a failed save changes nothing.</summary>
    private void SetFlags(IReadOnlyList<RoomMember> members, bool selected)
    {
        if (_onAir || _starting)
        {
            return;
        }

        var changed = members.Where(m => m.Selected != selected).ToList();
        if (changed.Count == 0)
        {
            return;
        }

        foreach (var member in changed)
        {
            _members[_members.IndexOf(member)] = member with { Selected = selected };
        }

        if (!TrySave())
        {
            foreach (var member in changed)
            {
                _members[_members.FindIndex(m => m.DeviceId == member.DeviceId)] = member;
            }
        }

        Refresh();
    }

    /// <summary>Saves the room. False, with <see cref="WallMessage.RoomNotSaved"/> showing, when it could not be.</summary>
    private bool TrySave()
    {
        if (_roomUnreadable)
        {
            // Writing a room over one that could not be read would lose it.
            return false;
        }

        try
        {
            _store.Save(_members.ToList());
            _saveFailed = false;
            return true;
        }
        catch (Exception)
        {
            _saveFailed = true;
            return false;
        }
    }

    private RoomMember? MemberOf(string deviceId) => _members.FirstOrDefault(m => m.DeviceId == deviceId);

    private PcTile TileOf(string deviceId) => Tiles.First(t => t.DeviceId == deviceId);

    /// <summary>Whether the running broadcast should be sending to this PC: selected, and not stopped by the presenter.</summary>
    private bool IsWanted(RoomMember? member) =>
        _onAir && member is { Selected: true } && !_stoppedByPresenter.Contains(member.DeviceId);

    private PcTileState StateOf(RoomMember member, PcTile tile, bool online, DateTimeOffset now)
    {
        if (_update?.IsUpdating(member.DeviceId) == true)
        {
            return PcTileState.Updating;
        }

        if (_onAir)
        {
            if (_sendingTo.Contains(member.DeviceId))
            {
                return tile.Drops.IsDropping(now) ? PcTileState.DroppingFrames : PcTileState.Receiving;
            }

            if (IsWanted(member))
            {
                return PcTileState.Reconnecting;
            }
        }

        if (online && member.DeviceId == _controlledId && !_viewOnly)
        {
            return PcTileState.Controlled;
        }

        if (online && _locked.Contains(member.DeviceId))
        {
            return PcTileState.Locked;
        }

        return online ? PcTileState.Ready : PcTileState.Offline;
    }

    private void Refresh()
    {
        var now = _now();
        var hardware = _broadcast.HardwareEncoderAvailable;
        if (!hardware && _selectedPreset != QualityPreset.SoftwareFallback)
        {
            _selectedPreset = QualityPreset.SoftwareFallback;
            Raise(nameof(SelectedPreset));
        }

        var selectable = !_onAir && !_starting;
        var updating = _update?.IsRunning == true;
        var ready = 0;
        var offline = 0;
        var receiving = 0;
        var selectedAndOnline = 0;
        var anyOnline = false;
        var offlineNames = new List<string>();
        var tickedOfflineNames = new List<string>();
        var droppingNames = new List<string>();
        var reconnectingNames = new List<string>();
        var locked = 0;
        var tickedOnline = 0;
        var tickedNotLocked = 0;

        foreach (var tile in Tiles)
        {
            var member = MemberOf(tile.DeviceId)!;
            var online = IsOnline(tile.DeviceId, now);
            anyOnline |= online;

            if (_onAir && _sendingTo.Contains(tile.DeviceId))
            {
                var stats = _broadcast.StatsFor(tile.DeviceId);
                tile.Drops.Observe(stats.FramesDropped, now);
                tile.FramesDropped = stats.FramesDropped;
                tile.FramesOffered = stats.FramesOffered;
            }

            var state = StateOf(member, tile, online, now);
            tile.State = state;
            if (state == PcTileState.Locked)
            {
                tile.ShowLocked();
            }
            else if (state is PcTileState.Offline or PcTileState.Reconnecting)
            {
                tile.ClearPicture();
            }
            else if (tile.Screen is TileScreen.Glyph or TileScreen.Locked)
            {
                if (_pictures.TryGetValue(tile.DeviceId, out var remembered))
                {
                    tile.ShowPicture(remembered);
                }
                else
                {
                    tile.ClearPicture();
                }
            }

            ResolveLockAsk(tile, now);
            ResolvePowerAsk(tile, now);
            ResolveWebsiteAsk(tile, now);

            tile.StatusText = WallText.Status(state, tile.FramesDropped);
            tile.DetailSentence = WallText.DetailSentence(state, tile.SendDetail);
            tile.CanSelect = selectable && online;
            tile.CanControl = online && selectable && !updating && !_isThisPc(AsDialled(member).LastAddress);
            var outOfDate = _update?.OutOfDate(tile.DeviceId);
            tile.IsOutOfDate = outOfDate is not null;
            tile.OutOfDateTip = outOfDate is null ? string.Empty : Phrase.Format(Strings.Tile_OutOfDate, ("version", outOfDate.ToString()));
            tile.IsSelected = tile.CanSelect && member.Selected;
            tile.IsOnAir = _onAir;
            tile.ReceivingForText = _onAir ? WallText.Elapsed(now - _startedAt) : string.Empty;
            tile.SelectBoxName = WallText.SelectBoxName(tile.Name);
            tile.DetailsButtonName = WallText.DetailsButtonName(tile.Name);
            tile.TileName = WallText.TileName(tile.Name, tile.StatusText, tile.SendMark, tile.SendPercent);

            if (member.Selected && online)
            {
                selectedAndOnline++;
                tickedOnline++;
                if (!_locked.Contains(tile.DeviceId))
                {
                    tickedNotLocked++;
                }
            }

            switch (state)
            {
                case PcTileState.Ready:
                case PcTileState.Controlled:
                    ready++;
                    break;
                case PcTileState.Offline:
                    offline++;
                    offlineNames.Add(tile.Name);
                    if (member.Selected)
                    {
                        tickedOfflineNames.Add(tile.Name);
                    }

                    break;
                case PcTileState.Receiving:
                    receiving++;
                    break;
                case PcTileState.DroppingFrames:
                    droppingNames.Add(tile.Name);
                    break;
                case PcTileState.Reconnecting:
                    reconnectingNames.Add(tile.Name);
                    break;
                case PcTileState.Locked:
                    locked++;
                    break;
            }
        }

        var empty = Tiles.Count == 0;
        Set(ref _pills, _onAir
            ? WallText.PillsOnAir(receiving, droppingNames.Count, reconnectingNames.Count, locked)
            : WallText.PillsOffAir(ready, locked, offline), nameof(Pills), SamePills);
        Set(ref _barLine1, empty ? WallText.EmptyRoomLine1 : _onAir ? WallText.OnAirLine1 : WallText.SelectedLine(selectedAndOnline, Tiles.Count), nameof(BarLine1));
        Set(ref _barLine2, empty
            ? WallText.EmptyRoomLine2
            : _onAir ? OnAirLine2(receiving, droppingNames, reconnectingNames) : OffAirLine2(offlineNames), nameof(BarLine2));
        Set(ref _elapsedText, _onAir ? WallText.Elapsed(now - _startedAt) : string.Empty, nameof(ElapsedText));
        Set(ref _canStart, selectable && !updating && !_roomUnreadable && selectedAndOnline > 0 && _controlledId is null, nameof(CanStart));
        Set(ref _canChooseQuality, selectable && hardware, nameof(CanChooseQuality));
        Set(ref _canLock, selectable && !updating && tickedOnline > 0, nameof(CanLock));
        if (Set(ref _lockButtonUnlocks, _canLock && tickedNotLocked == 0, nameof(LockButtonUnlocks)))
        {
            Raise(nameof(LockButtonText));
        }

        Set(ref _lockPanelTitle, WallText.LockPanelTitle(tickedNotLocked), nameof(LockPanelTitle));
        Set(ref _lockPanelOfflineLine, WallText.LockOfflineLine(tickedOfflineNames), nameof(LockPanelOfflineLine));
        Set(ref _canPower, selectable && !updating && tickedOnline > 0, nameof(CanPower));
        Set(ref _shutDownMenuText, WallText.ShutDownMenu(tickedOnline), nameof(ShutDownMenuText));
        Set(ref _restartMenuText, WallText.RestartMenu(tickedOnline), nameof(RestartMenuText));
        Set(ref _canOpenWebsite, !_starting && !updating && tickedOnline > 0, nameof(CanOpenWebsite));
        Set(ref _websitePanelTitle, WallText.WebsitePanelTitle(tickedOnline), nameof(WebsitePanelTitle));
        Set(ref _websitePanelOfflineLine, WallText.WebsiteOfflineLine(tickedOfflineNames), nameof(WebsitePanelOfflineLine));
        Set(ref _onAirShown, _onAir, nameof(IsOnAir));

        // The update's line comes before "No PCs can be reached": a console away from the room can still update itself.
        var updateMessage = _update?.Message(id => MemberOf(id)?.DisplayName);
        if (Set(ref _message, updating ? updateMessage
            : _roomUnreadable ? WallMessage.RoomUnreadable
            : _broadcastStopped ? WallMessage.BroadcastStopped
            : _saveFailed ? WallMessage.RoomNotSaved
            : updateMessage is not null ? updateMessage
            : !empty && !anyOnline ? WallMessage.NoPcReachable
            : _backId is not null && _sendingTo.Contains(_backId) && now < _backUntil ? _backMessage
            : !hardware ? WallMessage.SoftwareEncoding
            : null, nameof(Message)))
        {
            Raise(nameof(IsMessageOpen));
            Raise(nameof(MessageTitle));
            Raise(nameof(MessageText));
            Raise(nameof(MessageActionLabel));
            Raise(nameof(HasMessageAction));
            Raise(nameof(MessageKind));
            Raise(nameof(MessageActionUpdates));
        }

        Set(ref _isUpdating, updating, nameof(IsUpdating));
        Set(ref _updateProgress, _update?.Progress ?? 0, nameof(UpdateProgress));
        Set(ref _canUpdate, MessageActionUpdates && !updating && selectable && _controlledId is null && _locked.Count == 0, nameof(CanUpdate));

        // The rates are the real ones for this PC: its display, scaled to the chosen ceiling.
        var display = _broadcast.DisplaySize;
        var encodeSize = display.Width > 0 && display.Height > 0
            ? FrameSizing.EncodeSize(display, _selectedPreset.Ceiling)
            : _selectedPreset.Ceiling;
        var culture = CultureInfo.CurrentCulture;
        var choices = new[] { Sharpness.Light, Sharpness.Standard, Sharpness.Sharp }
            .Select(s => new SharpnessChoice(s, WallText.SharpnessText(s, VideoBitrate.BitsPerSecond(encodeSize, _selectedPreset.Fps, s), culture)))
            .ToList();
        var rate = VideoBitrate.BitsPerSecond(encodeSize, _selectedPreset.Fps, _sharpness);
        Set(ref _sharpnessChoices, choices, nameof(SharpnessChoices), (a, b) => a.SequenceEqual(b));
        Set(ref _selectedSharpness, choices.Single(c => c.Value == _sharpness), nameof(SelectedSharpness));
        Set(ref _qualityButtonText, WallText.QualityButton(_selectedPreset.Label, rate, culture), nameof(QualityButtonText));
        Set(ref _qualityPickerName, WallText.QualityPickerName(_qualityButtonText), nameof(QualityPickerName));
        Set(ref _networkLoadText, WallText.NetworkLoad(rate, selectedAndOnline, culture), nameof(NetworkLoadText));
    }

    /// <summary>Forgets a Lock or Unlock the PC has answered; past its deadline, names the PC in the bar.</summary>
    private void ResolveLockAsk(PcTile tile, DateTimeOffset now)
    {
        if (!_lockAsked.TryGetValue(tile.DeviceId, out var ask))
        {
            return;
        }

        if (_locked.Contains(tile.DeviceId) == ask.Locked)
        {
            _lockAsked.Remove(tile.DeviceId);
        }
        else if (now >= ask.Deadline)
        {
            _lockAsked.Remove(tile.DeviceId);
            (ask.Locked ? _didNotLock : _didNotUnlock).Add(tile.Name);
        }
    }

    /// <summary>Past its deadline, names a PC that has not answered a Shut down or Restart in the bar.</summary>
    private void ResolvePowerAsk(PcTile tile, DateTimeOffset now)
    {
        if (_powerAsked.TryGetValue(tile.DeviceId, out var ask) && now >= ask.Deadline)
        {
            _powerAsked.Remove(tile.DeviceId);
            (ask.Action == PowerAction.Restart ? _didNotRestart : _didNotShutDown).Add(tile.Name);
        }
    }

    /// <summary>Past its deadline, names a PC that has not answered a website in the bar.</summary>
    private void ResolveWebsiteAsk(PcTile tile, DateTimeOffset now)
    {
        if (_websiteAsked.TryGetValue(tile.DeviceId, out var deadline) && now >= deadline)
        {
            _websiteAsked.Remove(tile.DeviceId);
            _didNotOpen.Add(tile.Name);
        }
    }

    private string OnAirLine2(int receiving, IReadOnlyList<string> droppingNames, IReadOnlyList<string> reconnectingNames) =>
        string.Join(' ', new[]
        {
            WallText.OnAirLine(receiving, droppingNames, reconnectingNames),
            WallText.DidNotOpenLine(_didNotOpen),
        }.Where(l => l.Length > 0));

    private string OffAirLine2(IReadOnlyList<string> offlineNames)
    {
        if (_controlLine.Length > 0)
        {
            return _controlLine;
        }

        var failed = string.Join(' ', new[]
        {
            WallText.DidNotLockLine(_didNotLock),
            WallText.DidNotUnlockLine(_didNotUnlock),
            WallText.DidNotShutDownLine(_didNotShutDown),
            WallText.DidNotRestartLine(_didNotRestart),
            WallText.DidNotOpenLine(_didNotOpen),
        }.Where(l => l.Length > 0));
        return failed.Length > 0 ? failed : WallText.OfflineLine(offlineNames);
    }

    private static bool SamePills(IReadOnlyList<WallPill> a, IReadOnlyList<WallPill> b) => a.SequenceEqual(b);

    private bool Set<T>(ref T field, T value, string name, Func<T, T, bool>? same = null)
    {
        if (same is null ? EqualityComparer<T>.Default.Equals(field, value) : same(field, value))
        {
            return false;
        }

        field = value;
        Raise(name);
        return true;
    }

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
