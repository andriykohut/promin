using System.Globalization;
using Promin.Master.Core.Sending;
using Promin.Protocol.Messages;
using Promin.Protocol.Video;

namespace Promin.Master.Core.Wall;

/// <summary>Every string the room wall shows, from counts and names, so the wording is tested on its own.</summary>
public static class WallText
{
    public static string EmptyRoomLine1 => Strings.Wall_EmptyLine1;

    public static string EmptyRoomLine2 => Strings.Wall_EmptyLine2;

    public static string OnAirLine1 => Strings.Wall_OnAir;

    public static string Status(PcTileState state, int framesDropped) => state switch
    {
        PcTileState.Ready => Strings.Status_Ready,
        PcTileState.Offline => Strings.Status_Offline,
        PcTileState.Receiving => Strings.Status_Receiving,
        PcTileState.DroppingFrames => Phrase.Format(Strings.Status_FramesDropped, ("count", framesDropped)),
        PcTileState.Reconnecting => Strings.Status_Reconnecting,
        PcTileState.Locked => Strings.Status_Locked,
        PcTileState.Controlled => Strings.Status_Controlled,
        PcTileState.Updating => Strings.Status_Updating,
        _ => string.Empty,
    };

    /// <summary>The header pills off air. A pill whose count is 0 is left out.</summary>
    public static IReadOnlyList<WallPill> PillsOffAir(int ready, int locked, int offline) =>
        Pills(
            (PcTileState.Ready, ready, Strings.Pill_Ready),
            (PcTileState.Locked, locked, Strings.Pill_Locked),
            (PcTileState.Offline, offline, Strings.Pill_Offline));

    /// <summary>The header pills on air. A pill whose count is 0 is left out.</summary>
    public static IReadOnlyList<WallPill> PillsOnAir(int receiving, int dropping, int reconnecting, int locked) =>
        Pills(
            (PcTileState.Receiving, receiving, Strings.Pill_Receiving),
            (PcTileState.DroppingFrames, dropping, Strings.Pill_Dropping),
            (PcTileState.Reconnecting, reconnecting, Strings.Pill_Reconnecting),
            (PcTileState.Locked, locked, Strings.Pill_Locked));

    public static string SelectedLine(int selectedAndOnline, int all) =>
        Phrase.Format(Strings.Wall_Selected, ("selected", selectedAndOnline), ("all", all));

    public static string OfflineLine(IReadOnlyList<string> offlineNames) => offlineNames.Count switch
    {
        0 => string.Empty,
        1 => Phrase.Format(Strings.Wall_OfflineOne, ("name", offlineNames[0])),
        var n => Phrase.Format(Strings.Wall_OfflineMany, ("count", n)),
    };

    /// <summary>The lock panel's title, counting the PCs it will lock.</summary>
    public static string LockPanelTitle(int count) => Phrase.Format(Strings.Lock_PanelTitle, ("count", count));

    /// <summary>Says the offline PCs will not be locked: the name for one, the count for several; empty for none.</summary>
    public static string LockOfflineLine(IReadOnlyList<string> names) => NamesLine(names, Strings.Lock_OfflineOne, Strings.Lock_OfflineMany);

    public static string DidNotLockLine(IReadOnlyList<string> names) => NamesLine(names, Strings.Lock_DidNotLockOne, Strings.Lock_DidNotLockMany);

    public static string DidNotUnlockLine(IReadOnlyList<string> names) => NamesLine(names, Strings.Lock_DidNotUnlockOne, Strings.Lock_DidNotUnlockMany);

    public static string ShutDownMenu(int count) => Phrase.Format(Strings.Power_ShutDownMenu, ("count", count));

    public static string RestartMenu(int count) => Phrase.Format(Strings.Power_RestartMenu, ("count", count));

    /// <summary>The confirmation's title for the PCs the order goes to: the name for one, the count for several.</summary>
    public static string PowerConfirmTitle(PowerAction action, IReadOnlyList<string> names) => action == PowerAction.Restart
        ? NamesLine(names, Strings.Power_RestartTitleOne, Strings.Power_RestartTitleMany)
        : NamesLine(names, Strings.Power_ShutDownTitleOne, Strings.Power_ShutDownTitleMany);

    public static string PowerConfirmText(int count) => count == 1 ? Strings.Power_LostWorkOne : Strings.Power_LostWorkMany;

    public static string DidNotShutDownLine(IReadOnlyList<string> names) => NamesLine(names, Strings.Power_DidNotShutDownOne, Strings.Power_DidNotShutDownMany);

    public static string DidNotRestartLine(IReadOnlyList<string> names) => NamesLine(names, Strings.Power_DidNotRestartOne, Strings.Power_DidNotRestartMany);

    public static string WebsitePanelTitle(int count) => Phrase.Format(Strings.Website_PanelTitle, ("count", count));

    /// <summary>Says the offline PCs will not open the page: the name for one, the count for several; empty for none.</summary>
    public static string WebsiteOfflineLine(IReadOnlyList<string> names) => NamesLine(names, Strings.Website_OfflineOne, Strings.Website_OfflineMany);

    public static string DidNotOpenLine(IReadOnlyList<string> names) => NamesLine(names, Strings.Website_DidNotOpenOne, Strings.Website_DidNotOpenMany);

    public static string CouldNotControlLine(string name) => Phrase.Format(Strings.Control_CouldNotStart, ("name", name));

    public static string ControlLostLine(string name) => Phrase.Format(Strings.Control_Lost, ("name", name));

    public static string CouldNotViewLine(string name) => Phrase.Format(Strings.View_CouldNotStart, ("name", name));

    public static string ViewLostLine(string name) => Phrase.Format(Strings.View_Lost, ("name", name));

    public static string OnAirLine(int receiving, IReadOnlyList<string> dropping, IReadOnlyList<string> reconnecting)
    {
        var allWell = dropping.Count == 0 && reconnecting.Count == 0;
        var parts = new List<string>
        {
            receiving switch
            {
                0 => Strings.Wall_ReceivingNone,
                > 1 when allWell => Phrase.Format(Strings.Wall_ReceivingAll, ("count", receiving)),
                _ => Phrase.Format(Strings.Wall_Receiving, ("count", receiving)),
            },
        };
        if (dropping.Count > 0)
        {
            parts.Add(dropping.Count == 1
                ? Phrase.Format(Strings.Wall_DroppingOne, ("name", dropping[0]))
                : Phrase.Format(Strings.Wall_DroppingMany, ("count", dropping.Count)));
        }

        if (reconnecting.Count > 0)
        {
            parts.Add(reconnecting.Count == 1
                ? Phrase.Format(Strings.Wall_ReconnectingOne, ("name", reconnecting[0]))
                : Phrase.Format(Strings.Wall_ReconnectingMany, ("count", reconnecting.Count)));
        }

        return string.Join(' ', parts);
    }

    /// <summary><c>m:ss</c> under an hour, <c>h:mm:ss</c> from an hour.</summary>
    public static string Elapsed(TimeSpan elapsed) =>
        elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{(int)elapsed.TotalMinutes}:{elapsed.Seconds:00}";

    /// <summary>The state's sentence, when it is not healthy, then <paramref name="sendDetail"/>; either may be empty.</summary>
    public static string DetailSentence(PcTileState state, string sendDetail)
    {
        var sentence = state switch
        {
            PcTileState.DroppingFrames => Strings.Detail_Dropping,
            PcTileState.Reconnecting => Strings.Detail_Reconnecting,
            PcTileState.Offline => Strings.Detail_Offline,
            _ => string.Empty,
        };
        return sentence.Length == 0 || sendDetail.Length == 0 ? sentence + sendDetail : $"{sentence} {sendDetail}";
    }

    public static string SharpnessText(Sharpness sharpness, int bitsPerSecond, CultureInfo culture) =>
        Phrase.Format(Strings.Wall_WithRate, ("label", Name(sharpness)), ("rate", Mbit(bitsPerSecond, culture)));

    public static string QualityButton(string presetLabel, int bitsPerSecond, CultureInfo culture) =>
        Phrase.Format(Strings.Wall_WithRate, ("label", presetLabel), ("rate", Mbit(bitsPerSecond, culture)));

    /// <summary>What the broadcast costs the network, for <paramref name="pcs"/> PCs selected and online.</summary>
    public static string NetworkLoad(int bitsPerSecond, int pcs, CultureInfo culture)
    {
        var rate = Mbit(bitsPerSecond, culture);
        return pcs switch
        {
            0 => string.Empty,
            1 => Phrase.Format(Strings.Wall_LoadOne, ("rate", rate)),
            _ => Phrase.Format(
                Strings.Wall_LoadMany,
                ("rate", rate),
                ("total", ((long)bitsPerSecond * pcs / 1_000_000.0).ToString("0", culture)),
                ("count", pcs)),
        };
    }

    // What a screen reader hears.

    public static string SelectBoxName(string pcName) => Phrase.Format(Strings.Wall_SelectName, ("name", pcName));

    public static string DetailsButtonName(string pcName) => Phrase.Format(Strings.Wall_DetailsName, ("name", pcName));

    public static string TileName(string pcName, string statusText, TileSendMark sendMark, int sendPercent) => sendMark switch
    {
        TileSendMark.Sending => $"{pcName}, {statusText}, {Phrase.Format(Strings.TileSend_Sending, ("percent", sendPercent))}",
        TileSendMark.Done => $"{pcName}, {statusText}, {Strings.TileSend_Done}",
        TileSendMark.NotSent => $"{pcName}, {statusText}, {Strings.TileSend_NotSent}",
        _ => $"{pcName}, {statusText}",
    };

    public static string QualityPickerName(string qualityButtonText) => $"{Strings.Quality}, {qualityButtonText}";

    private static string Mbit(int bitsPerSecond, CultureInfo culture) => (bitsPerSecond / 1_000_000.0).ToString("0.0", culture);

    private static string Name(Sharpness sharpness) => sharpness switch
    {
        Sharpness.Light => Strings.Sharpness_Light,
        Sharpness.Sharp => Strings.Sharpness_Sharp,
        _ => Strings.Sharpness_Standard,
    };

    private static string NamesLine(IReadOnlyList<string> names, string one, string many) => names.Count switch
    {
        0 => string.Empty,
        1 => Phrase.Format(one, ("name", names[0])),
        var n => Phrase.Format(many, ("count", n)),
    };

    // The word after a pill's count depends on the count in some languages, so each is a plural text.
    private static IReadOnlyList<WallPill> Pills(params (PcTileState State, int Count, string Word)[] pills) =>
        pills.Where(p => p.Count > 0)
            .Select(p => new WallPill(p.State, p.Count, Phrase.Format(p.Word, ("count", p.Count))))
            .ToList();
}
