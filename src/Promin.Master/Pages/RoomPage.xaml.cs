using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using Promin.Master.Control;
using Promin.Master.Controls;
using Promin.Master.Core;
using Promin.Master.Core.Control;
using Promin.Master.Core.Sending;
using Promin.Master.Core.Wall;
using Promin.Protocol.Messages;
using Promin.Protocol.Transport;
using Promin.Protocol.Video;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Windows.UI.ViewManagement;

namespace Promin.Master.Pages;

/// <summary>
/// The room wall. Everything it shows comes from <see cref="RoomWallViewModel"/> and, for a send,
/// <see cref="RoomSend"/>; this file only binds, forwards clicks, ticks them once a second, opens the
/// dialogs, and plays the one animation the design allows. The page is kept across navigation so the
/// wall, and a running broadcast or send, survive a visit to Set up devices.
/// </summary>
public sealed partial class RoomPage : Page
{
    private static readonly TimeSpan LightUpStagger = TimeSpan.FromMilliseconds(45);

    private static readonly TimeSpan OwnAddressesLife = TimeSpan.FromSeconds(30);

    private readonly DispatcherQueueTimer _timer;
    private readonly UISettings _uiSettings = new();
    private readonly Storyboard _pulse = new() { RepeatBehavior = RepeatBehavior.Forever, AutoReverse = true };

    // Reading the network interfaces is slow and the wall asks once per PC on every tick.
    private IReadOnlyList<IPAddress> _ownAddresses = [];
    private DateTimeOffset _ownAddressesReadAt = DateTimeOffset.MinValue;

    // One control window at most; a request while a start is under way is dropped, so two sessions cannot both open one.
    private ControlWindow? _controlWindow;
    private bool _startingControl;

    private IReadOnlyList<IPAddress> OwnAddresses()
    {
        var now = DateTimeOffset.Now;
        if (now - _ownAddressesReadAt >= OwnAddressesLife)
        {
            _ownAddresses = ConsoleOnThisPc.OwnAddresses();
            _ownAddressesReadAt = now;
        }

        return _ownAddresses;
    }

    public RoomPage()
    {
        var services = App.Services;
        ViewModel = new RoomWallViewModel(
            services.RoomStore,
            services.Discovery,
            services.Broadcast,
            services.Connections,
            services.Pairing,
            services.WallSettings,
            () => DateTimeOffset.Now,
            action => DispatcherQueue.TryEnqueue(() => action()),
            address => IPAddress.TryParse(address, out var ip) && ConsoleOnThisPc.Is(ip, OwnAddresses()),
            services.Updates);
        Sending = new RoomSend(
            services.Files,
            deviceId => ViewModel.Tiles.FirstOrDefault(t => t.DeviceId == deviceId),
            () => DateTimeOffset.Now,
            action => DispatcherQueue.TryEnqueue(() => action()));

        InitializeComponent();
        LockMessage.MaxLength = LockLimits.MaxMessageLength;

        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) =>
        {
            ViewModel.Tick();
            Sending.Tick();
            services.Updates.Tick();
        };

        var fade = new DoubleAnimation { From = 1, To = 0.3, Duration = new Duration(TimeSpan.FromMilliseconds(900)) };
        Storyboard.SetTarget(fade, Pulse);
        Storyboard.SetTargetProperty(fade, "Opacity");
        _pulse.Children.Add(fade);

        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        // Let go before it ends: the view model has already forgotten the session, and the window's late Ended must not
        // end a newer session on the same PC.
        ViewModel.ControlMustEnd += () =>
        {
            var window = _controlWindow;
            _controlWindow = null;
            window?.End();
        };
    }

    public RoomWallViewModel ViewModel { get; }

    public RoomSend Sending { get; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel.Activate();
        _timer.Start();
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        _timer.Stop();
        base.OnNavigatedFrom(e);
    }

    // The bindings' helpers. Every argument is a value type: a function over a null object is never re-run.

    public Visibility Not(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public Visibility SelectionLinksVisibility(bool onAir, bool emptyRoom) => onAir || emptyRoom ? Visibility.Collapsed : Visibility.Visible;

    public InfoBarSeverity SeverityOf(WallMessageKind kind) => kind switch
    {
        WallMessageKind.Error => InfoBarSeverity.Error,
        WallMessageKind.Warning => InfoBarSeverity.Warning,
        _ => InfoBarSeverity.Informational,
    };

    public InfoBarSeverity StripSeverity(SendStripKind kind) => kind switch
    {
        SendStripKind.SomeMissed => InfoBarSeverity.Warning,
        SendStripKind.AllSent => InfoBarSeverity.Success,
        SendStripKind.SourceFailed => InfoBarSeverity.Error,
        _ => InfoBarSeverity.Informational,
    };

    public bool CanSendFiles(bool sending, bool emptyRoom, bool updating) => !sending && !emptyRoom && !updating;

    /// <summary>The Send button: available while either of its menu items is.</summary>
    public bool CanSend(bool sending, bool emptyRoom, bool updating, bool canOpenWebsite) =>
        CanSendFiles(sending, emptyRoom, updating) || canOpenWebsite;

    /// <summary>The strip's button: Stop sending is always available; Send again, which starts a send, not during an update.</summary>
    public bool CanStripAction(bool sending, bool updating) => sending || !updating;

    /// <summary>The bar's button: Set up devices is always available; Update only when the room is idle and no files are going out.</summary>
    public bool CanMessageAction(bool updates, bool canUpdate, bool sending) => !updates || (canUpdate && !sending);

    public Visibility Showing(double progress) => progress > 0 ? Visibility.Visible : Visibility.Collapsed;

    public Visibility NotEmpty(string value) => string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;

    public string LockGlyph(bool unlocks) => unlocks ? "\uE785" : "\uE72E";

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(RoomWallViewModel.IsOnAir))
        {
            return;
        }

        if (!ViewModel.IsOnAir)
        {
            _pulse.Stop();
            return;
        }

        if (!_uiSettings.AnimationsEnabled)
        {
            return;
        }

        _pulse.Begin();
        for (var i = 0; i < ViewModel.Tiles.Count; i++)
        {
            if (WallRepeater.TryGetElement(i) is PcTileControl { Tile.State: PcTileState.Receiving } tile)
            {
                tile.PlayLightUp(LightUpStagger * i);
            }
        }
    }

    // Navigation and the bar.

    // No slide: the design allows no decorative animation on these screens.
    private void SetUpDevices_Click(object sender, RoutedEventArgs e) =>
        Frame.Navigate(typeof(SetupPage), null, new SuppressNavigationTransitionInfo());

    private async void MessageAction_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.MessageActionUpdates)
        {
            await Guarded(ViewModel.UpdateAsync);
        }
        else
        {
            SetUpDevices_Click(sender, e);
        }
    }

    private async void Start_Click(object sender, RoutedEventArgs e) => await Guarded(ViewModel.StartAsync);

    private void Stop_Click(object sender, RoutedEventArgs e) => ViewModel.Stop();

    private void SelectAll_Click(object sender, RoutedEventArgs e) => ViewModel.SelectAll();

    private void Clear_Click(object sender, RoutedEventArgs e) => ViewModel.ClearSelection();

    // The send: the window, then the strip's button and X.

    private async void SendFiles_Click(object sender, RoutedEventArgs e) => await Guarded(async () =>
    {
        var dialog = new SendFilesDialog(ViewModel.SendTargets()) { XamlRoot = XamlRoot };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary && dialog.Package is { } package)
        {
            Sending.Start(package, dialog.Model.OpenOnArrival, ViewModel.SendTargets().Current(dialog.Model.Chosen));
        }
    });

    private void StripAction_Click(object sender, RoutedEventArgs e) => Sending.StripAction();

    private void SendStrip_CloseButtonClick(InfoBar sender, object args) => Sending.CloseStrip();

    private void ShutDown_Click(object sender, RoutedEventArgs e) => _ = PowerAsync(PowerAction.ShutDown, Strings.Power_ShutDown);

    private void Restart_Click(object sender, RoutedEventArgs e) => _ = PowerAsync(PowerAction.Restart, Strings.Power_Restart);

    private async Task PowerAsync(PowerAction action, string confirm)
    {
        var targets = ViewModel.PowerTargets();
        if (await RoomDialogs.ConfirmPowerAsync(XamlRoot, ViewModel.PowerConfirmTitle(action), ViewModel.PowerConfirmText, confirm))
        {
            ViewModel.Power(action, targets);
        }
    }

    // The lock: the button unlocks at once or opens the panel; the panel locks from its button or Enter.

    private void Lock_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.LockButtonUnlocks)
        {
            ViewModel.Unlock();
        }
        else
        {
            FlyoutBase.ShowAttachedFlyout((FrameworkElement)sender);
        }
    }

    private void Website_Click(object sender, RoutedEventArgs e) => FlyoutBase.ShowAttachedFlyout(SendButton);

    // The address stays from the last time, selected so that typing replaces it.
    private void WebsitePanel_Opening(object sender, object e)
    {
        WebsiteHint.Visibility = Visibility.Collapsed;
        WebsiteAddress.SelectAll();
    }

    private void WebsiteAddress_TextChanged(object sender, TextChangedEventArgs e) => WebsiteHint.Visibility = Visibility.Collapsed;

    private void WebsiteAddress_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            OpenWebsite();
        }
    }

    private void OpenWebsite_Click(object sender, RoutedEventArgs e) => OpenWebsite();

    private void OpenWebsite()
    {
        if (ViewModel.OpenWebsite(WebsiteAddress.Text))
        {
            WebsitePanel.Hide();
            return;
        }

        WebsiteHint.Visibility = Visibility.Visible;
        DispatcherQueue.TryEnqueue(() =>
            FrameworkElementAutomationPeer.CreatePeerForElement(WebsiteHint)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged));
    }

    private void LockPanel_Opening(object sender, object e) => LockMessage.Text = string.Empty;

    private void LockMessage_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == Windows.System.VirtualKey.Enter)
        {
            e.Handled = true;
            LockNow();
        }
    }

    private void LockNow_Click(object sender, RoutedEventArgs e) => LockNow();

    private void LockNow()
    {
        ViewModel.Lock(LockMessage.Text);
        LockPanel.Hide();
    }

    // The picker: the two groups show the view model's choice when it opens and hand a change back.

    private void Picker_Opening(object sender, object e)
    {
        QualityRadios.SelectedItem = ViewModel.SelectedPreset;
        SharpnessRadios.SelectedItem = ViewModel.SelectedSharpness;
    }

    private void QualityRadios_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (QualityRadios.SelectedItem is QualityPreset preset)
        {
            ViewModel.SelectedPreset = preset;

            // The sharpness rows were rebuilt with the new rates; the chosen one is shown again.
            SharpnessRadios.SelectedItem = ViewModel.SelectedSharpness;
        }
    }

    private void SharpnessRadios_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SharpnessRadios.SelectedItem is SharpnessChoice choice)
        {
            ViewModel.SelectedSharpness = choice;
        }
    }

    // The tiles: each raises what the presenter asked for; the page answers through the view model.

    private void Wall_ElementPrepared(ItemsRepeater sender, ItemsRepeaterElementPreparedEventArgs args)
    {
        if (args.Element is PcTileControl tile)
        {
            tile.Toggled += ViewModel.ToggleSelected;
            tile.StopSendingRequested += ViewModel.StopSendingTo;
            tile.RenameRequested += Rename;
            tile.RemoveRequested += Remove;
            tile.ViewRequested += ViewPc;
            tile.ControlRequested += ControlPc;
        }
    }

    private void Wall_ElementClearing(ItemsRepeater sender, ItemsRepeaterElementClearingEventArgs args)
    {
        if (args.Element is PcTileControl tile)
        {
            tile.Toggled -= ViewModel.ToggleSelected;
            tile.StopSendingRequested -= ViewModel.StopSendingTo;
            tile.RenameRequested -= Rename;
            tile.RemoveRequested -= Remove;
            tile.ViewRequested -= ViewPc;
            tile.ControlRequested -= ControlPc;
        }
    }

    private async void Rename(PcTile tile) => await Guarded(async () =>
    {
        if (await RoomDialogs.RenameAsync(XamlRoot, tile.Name) is { } newName)
        {
            ViewModel.Rename(tile, newName);
        }
    });

    private async void Remove(PcTile tile) => await Guarded(async () =>
    {
        if (await RoomDialogs.ConfirmRemoveAsync(XamlRoot, tile.Name))
        {
            ViewModel.Remove(tile);
        }
    });

    private void ViewPc(PcTile tile) => OpenSession(tile, viewOnly: true);

    private void ControlPc(PcTile tile)
    {
        if (ViewModel.IsViewing(tile))
        {
            _controlWindow?.TakeControl();
        }
        else
        {
            OpenSession(tile, viewOnly: false);
        }
    }

    private async void OpenSession(PcTile tile, bool viewOnly) => await Guarded(async () =>
    {
        if (_startingControl)
        {
            return;
        }

        IControlSession? session;
        _startingControl = true;
        try
        {
            session = viewOnly ? await ViewModel.StartViewingAsync(tile) : await ViewModel.StartControlAsync(tile);
        }
        finally
        {
            _startingControl = false;
        }

        if (session is null)
        {
            return;
        }

        var deviceId = tile.DeviceId;
        ControlWindow window;
        try
        {
            window = new ControlWindow(session, tile.Name, viewOnly, AppWindow.GetFromWindowId(XamlRoot.ContentIslandEnvironment.AppWindowId));
        }
        catch (Exception e)
        {
            // Without the window nothing would end the session, and the other PC would stay blocked.
            Trace.TraceError("The control window for {0} could not be opened: {1}", tile.Name, e);
            await session.DisposeAsync();
            ViewModel.ControlEnded(deviceId, ControlEnd.Closed);
            return;
        }

        // Only the window in charge reports: a window ended for a later session on the same PC must not end that one.
        window.TakingControl += () =>
        {
            if (_controlWindow == window)
            {
                ViewModel.TakingControl(deviceId);
            }
        };
        window.Ended += how =>
        {
            if (_controlWindow == window)
            {
                _controlWindow = null;
                ViewModel.ControlEnded(deviceId, how);
            }
        };
        _controlWindow = window;
        window.Open();
    });

    /// <summary>Runs a handler's work so that nothing it throws reaches the dispatcher.</summary>
    private static async Task Guarded(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (Exception e)
        {
            Trace.TraceError("This room: a handler failed unexpectedly: {0}", e);
        }
    }
}
