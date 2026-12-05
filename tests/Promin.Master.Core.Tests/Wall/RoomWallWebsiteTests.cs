using System.Globalization;
using Promin.Master.Core.Rooms;
using Promin.Master.Core.Tests.TestDoubles;
using Promin.Master.Core.Wall;

namespace Promin.Master.Core.Tests.Wall;

public sealed class RoomWallWebsiteTests
{
    private static readonly DateOnly PairedOn = new(2026, 9, 22);

    private readonly InMemoryRoomStore _store = new();
    private readonly FakeDiscovery _discovery = new();
    private readonly FakeBroadcastController _broadcast = new();
    private readonly FakeRoomConnections _connections = new();
    private readonly FakePairingClient _pairing = new();
    private readonly InMemoryWallSettings _settings = new();
    private DateTimeOffset _now = new(2026, 10, 3, 10, 0, 0, TimeSpan.Zero);

    public RoomWallWebsiteTests()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    }

    private static string Id(int n) => $"device-{n:00}";

    private static PcTile Tile(RoomWallViewModel vm, int n) => vm.Tiles.Single(t => t.DeviceId == Id(n));

    private void See(params int[] numbers)
    {
        foreach (var n in numbers)
        {
            _discovery.Raise(new AgentPc(Id(n), $"PC-{n:00}", $"192.168.1.{20 + n}", 17843));
        }
    }

    /// <summary>Ten members, every one ticked, every one seen but PC-07.</summary>
    private RoomWallViewModel TenWithSevenOffline()
    {
        for (var n = 1; n <= 10; n++)
        {
            _store.Members.Add(new RoomMember(Id(n), $"PC-{n:00}", $"192.168.1.{20 + n}", 17843, PairedOn, true));
        }

        var vm = new RoomWallViewModel(_store, _discovery, _broadcast, _connections, _pairing, _settings, () => _now, a => a());
        vm.Activate();
        See(1, 2, 3, 4, 5, 6, 8, 9, 10);
        vm.Tick();
        return vm;
    }

    private RoomWallViewModel OnlyTicked(int n)
    {
        var vm = TenWithSevenOffline();
        vm.ClearSelection();
        vm.ToggleSelected(Tile(vm, n));
        return vm;
    }

    [Fact]
    public void Website_WithNothingTicked_IsGreyed()
    {
        var vm = TenWithSevenOffline();
        vm.ClearSelection();
        Assert.False(vm.CanOpenWebsite);
    }

    [Fact]
    public void ThePanel_CountsTheTickedOnlinePcs_AndNamesTheOfflineOne()
    {
        var vm = TenWithSevenOffline();
        Assert.True(vm.CanOpenWebsite);
        Assert.Equal("Open a website on 9 PCs", vm.WebsitePanelTitle);
        Assert.Equal("PC-07 is offline and won’t open it.", vm.WebsitePanelOfflineLine);
    }

    [Fact]
    public void OpenWebsite_SendsTheAddressToEachTickedOnlinePc_WithHttpsAddedWhenMissing()
    {
        var vm = TenWithSevenOffline();

        Assert.True(vm.OpenWebsite("forms.gle/abc"));

        Assert.Equal(
            new[] { 1, 2, 3, 4, 5, 6, 8, 9, 10 }.Select(n => (Id(n), "https://forms.gle/abc")),
            _connections.WebsitesSent);
    }

    [Theory]
    [InlineData("file:///C:/Windows/System32/cmd.exe")]
    [InlineData("ms-settings:display")]
    [InlineData("   ")]
    public void OpenWebsite_ThatIsNotAWebAddress_ReturnsFalse_AndSendsNothing(string typed)
    {
        var vm = TenWithSevenOffline();

        Assert.False(vm.OpenWebsite(typed));
        Assert.Empty(_connections.WebsitesSent);
    }

    [Fact]
    public void ALockedPc_IsSentTheWebsite_AndStaysLocked()
    {
        var vm = OnlyTicked(3);
        _connections.RaiseLock(Id(3), true);
        vm.Tick();

        vm.OpenWebsite("https://forms.gle/abc");

        Assert.Equal([(Id(3), "https://forms.gle/abc")], _connections.WebsitesSent);
        Assert.Empty(_connections.UnlocksSent);
    }

    [Fact]
    public async Task OnAir_TheWebsiteGoesToThePcsOnAir_AndANoFollowsTheBroadcastLine()
    {
        var vm = OnlyTicked(3);
        await vm.StartAsync();
        Assert.True(vm.CanOpenWebsite);

        vm.OpenWebsite("https://forms.gle/abc");
        _connections.RaiseWebsite(Id(3), false);

        Assert.Equal([(Id(3), "https://forms.gle/abc")], _connections.WebsitesSent);
        Assert.EndsWith(" PC-03 did not open the website", vm.BarLine2, StringComparison.Ordinal);
    }

    [Fact]
    public void ANo_NamesThePcAtOnce()
    {
        var vm = OnlyTicked(3);
        vm.OpenWebsite("https://forms.gle/abc");

        _connections.RaiseWebsite(Id(3), false);

        Assert.Equal("PC-03 did not open the website", vm.BarLine2);
    }

    [Fact]
    public void AYes_NamesNothing()
    {
        var vm = OnlyTicked(3);
        vm.OpenWebsite("https://forms.gle/abc");

        _connections.RaiseWebsite(Id(3), true);
        _now += TimeSpan.FromSeconds(10);
        vm.Tick();

        Assert.DoesNotContain("did not", vm.BarLine2, StringComparison.Ordinal);
    }

    [Fact]
    public void NoAnswerInTenSeconds_NamesThePc_AndNotBefore()
    {
        var vm = TenWithSevenOffline();
        vm.OpenWebsite("https://forms.gle/abc");

        _now += TimeSpan.FromSeconds(9);
        vm.Tick();
        Assert.DoesNotContain("did not", vm.BarLine2, StringComparison.Ordinal);

        _now += TimeSpan.FromSeconds(1);
        vm.Tick();
        Assert.Equal("9 PCs did not open the website", vm.BarLine2);
    }

    [Fact]
    public void ALateYes_ClearsThePcsName()
    {
        var vm = OnlyTicked(3);
        vm.OpenWebsite("https://forms.gle/abc");
        _now += TimeSpan.FromSeconds(10);
        vm.Tick();
        Assert.Equal("PC-03 did not open the website", vm.BarLine2);

        _connections.RaiseWebsite(Id(3), true);

        Assert.DoesNotContain("did not", vm.BarLine2, StringComparison.Ordinal);
    }

    [Fact]
    public void TheNextWebsite_ClearsTheLine()
    {
        var vm = OnlyTicked(3);
        vm.OpenWebsite("https://forms.gle/abc");
        _connections.RaiseWebsite(Id(3), false);

        vm.OpenWebsite("https://forms.gle/abc");

        Assert.DoesNotContain("did not", vm.BarLine2, StringComparison.Ordinal);
    }
}
