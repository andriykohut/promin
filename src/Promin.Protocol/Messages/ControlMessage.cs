using System.Text.Json.Serialization;

namespace Promin.Protocol.Messages;

[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(PairJPakeRound1), "pairJPakeRound1")]
[JsonDerivedType(typeof(PairJPakeRound2), "pairJPakeRound2")]
[JsonDerivedType(typeof(PairChallengeRequest), "pairChallengeRequest")]
[JsonDerivedType(typeof(PairChallengeResponse), "pairChallengeResponse")]
[JsonDerivedType(typeof(PairAck), "pairAck")]
[JsonDerivedType(typeof(PairConfirm), "pairConfirm")]
[JsonDerivedType(typeof(StartBroadcast), "startBroadcast")]
[JsonDerivedType(typeof(StopBroadcast), "stopBroadcast")]
[JsonDerivedType(typeof(BroadcastReady), "broadcastReady")]
[JsonDerivedType(typeof(SendFiles), "sendFiles")]
[JsonDerivedType(typeof(SendItem), "sendItem")]
[JsonDerivedType(typeof(SendEnd), "sendEnd")]
[JsonDerivedType(typeof(SendDone), "sendDone")]
[JsonDerivedType(typeof(WatchLock), "watchLock")]
[JsonDerivedType(typeof(LockPc), "lockPc")]
[JsonDerivedType(typeof(UnlockPc), "unlockPc")]
[JsonDerivedType(typeof(LockState), "lockState")]
[JsonDerivedType(typeof(PowerPc), "powerPc")]
[JsonDerivedType(typeof(PowerState), "powerState")]
[JsonDerivedType(typeof(OpenWebsite), "openWebsite")]
[JsonDerivedType(typeof(WebsiteState), "websiteState")]
[JsonDerivedType(typeof(StartViewing), "startViewing")]
[JsonDerivedType(typeof(TakeControl), "takeControl")]
[JsonDerivedType(typeof(ControlState), "controlState")]
[JsonDerivedType(typeof(PointerMove), "pointerMove")]
[JsonDerivedType(typeof(PointerButton), "pointerButton")]
[JsonDerivedType(typeof(PointerWheel), "pointerWheel")]
[JsonDerivedType(typeof(KeyInput), "keyInput")]
[JsonDerivedType(typeof(ClipboardText), "clipboardText")]
[JsonDerivedType(typeof(RequestKeyframe), "requestKeyframe")]
[JsonDerivedType(typeof(AskVersion), "askVersion")]
[JsonDerivedType(typeof(AgentVersion), "agentVersion")]
[JsonDerivedType(typeof(OfferUpdate), "offerUpdate")]
[JsonDerivedType(typeof(UpdateAnswer), "updateAnswer")]
public abstract record ControlMessage;

/// <summary>
/// J-PAKE round 1 (RFC 8236), sent by each side: two public group elements and a Schnorr
/// proof of knowledge for each exponent (each proof is two big-endian unsigned integers).
/// </summary>
/// <remarks>
/// Every field is a <c>byte[]</c>/<c>byte[][]</c>: reference equality, so compare element-wise.
/// This is the largest message pairing sends (about 3 KB after base64) and must stay well
/// under <c>ControlMessageCodec.MaxFrameSize</c>.
/// </remarks>
public sealed record PairJPakeRound1(byte[] Gx1, byte[] Gx2, byte[][] ProofX1, byte[][] ProofX2) : ControlMessage;

/// <summary>
/// J-PAKE round 2 (RFC 8236), sent by each side: the group element <c>A</c> that carries the
/// room code, and a Schnorr proof of knowledge for the exponent behind it.
/// </summary>
/// <remarks>
/// Note: both fields are <c>byte[]</c>/<c>byte[][]</c>, which have reference equality semantics.
/// Record-level <c>==</c> comparisons will use reference equality, not value equality.
/// Tests must compare bytes element-wise or use <c>SequenceEqual</c>.
/// </remarks>
public sealed record PairJPakeRound2(byte[] A, byte[][] ProofX2s) : ControlMessage;

/// <summary>
/// First message of the mutual pairing handshake after J-PAKE: the master's challenge nonce.
/// </summary>
/// <remarks>
/// Note: <c>MasterNonce</c> is a <c>byte[]</c>, which has reference equality semantics.
/// Record-level <c>==</c> comparisons will use reference equality, not value equality.
/// Tests must compare bytes element-wise or use <c>SequenceEqual</c>.
/// </remarks>
public sealed record PairChallengeRequest(byte[] MasterNonce) : ControlMessage;

/// <summary>
/// Second message: the agent's proof over both nonces, plus the agent's own nonce — which is
/// what forces the master to prove the pre-shared key in turn (see <c>PairingCrypto</c>).
/// </summary>
/// <remarks>
/// Note: both fields are <c>byte[]</c>, which has reference equality semantics.
/// Record-level <c>==</c> comparisons will use reference equality, not value equality.
/// Tests must compare bytes element-wise or use <c>SequenceEqual</c>.
/// </remarks>
public sealed record PairChallengeResponse(byte[] AgentProof, byte[] AgentNonce) : ControlMessage;

/// <summary>
/// Third message: the master's verdict, carrying the master's own proof over both nonces when
/// the verdict is success. The agent must verify <see cref="MasterProof"/> before it pins
/// anything — <see cref="Success"/> alone is a claim any machine on the LAN can make.
/// </summary>
/// <remarks>
/// <c>PairAck(Success: false, MasterProof: null)</c> — see <see cref="Rejected"/> — is also the
/// abort signal either side sends when it gives up mid-handshake, so the peer fails fast instead
/// of blocking on a receive that will never complete.
/// <para>
/// Note: <c>MasterProof</c> is a <c>byte[]</c>, which has reference equality semantics.
/// Record-level <c>==</c> comparisons will use reference equality, not value equality.
/// Tests must compare bytes element-wise or use <c>SequenceEqual</c>.
/// </para>
/// </remarks>
public sealed record PairAck(bool Success, byte[]? MasterProof = null) : ControlMessage
{
    /// <summary>The "pairing did not happen" signal. Carries no proof, by definition.</summary>
    public static PairAck Rejected { get; } = new(Success: false, MasterProof: null);
}

/// <summary>
/// The agent's explicit "the pairing is recorded", sent after it has verified the master's
/// proof and pinned the master's certificate. The master pins only when it has read this.
/// </summary>
/// <remarks>
/// Success has to be something the agent says, not something the master infers. The stream
/// closing, a wait running out, or the connection going away all happen for reasons that have
/// nothing to do with acceptance — an agent that timed out closes its stream too — so none of
/// them may be read as one. It carries no proof of its own: it travels on the TLS connection the
/// handshake has just bound to both certificates.
/// </remarks>
public sealed record PairConfirm : ControlMessage;

public sealed record StartBroadcast(int Width, int Height, int TargetFps) : ControlMessage;
public sealed record StopBroadcast : ControlMessage;
public sealed record BroadcastReady : ControlMessage;

/// <summary>
/// Opens a send stream: how many file bytes follow in all, so the receiver can check its free
/// space before anything is written, and whether to open the items once they have arrived.
/// </summary>
public sealed record SendFiles(long TotalBytes, bool Open) : ControlMessage;

/// <summary>
/// One item of a send, named relative to the receiving folder with '/' separators. A file's
/// <paramref name="Length"/> raw bytes follow this message at once; a folder has none.
/// </summary>
public sealed record SendItem(string Path, long Length, bool IsFolder) : ControlMessage;

/// <summary>The sender has no more items on this stream.</summary>
public sealed record SendEnd : ControlMessage;

/// <summary>The receiver's one answer on a send stream.</summary>
public sealed record SendDone(SendOutcome Outcome) : ControlMessage;

/// <summary>The console PC's first message on the lock stream: from here the agent PC reports its lock state on it.</summary>
public sealed record WatchLock : ControlMessage;

/// <summary>Locks the agent PC's screen and input, showing <paramref name="Message"/> (see <see cref="LockLimits.Clean"/>).</summary>
public sealed record LockPc(string Message) : ControlMessage;

/// <summary>Lifts the lock.</summary>
public sealed record UnlockPc : ControlMessage;

/// <summary>The agent PC's report on the lock stream: whether it is locked now.</summary>
public sealed record LockState(bool Locked) : ControlMessage;

public enum PowerAction { ShutDown, Restart }

/// <summary>The console PC's order to shut down or restart the agent PC, on the lock stream.</summary>
public sealed record PowerPc(PowerAction Action) : ControlMessage;

/// <summary>The agent PC's answer to a <see cref="PowerPc"/> on the lock stream: whether Windows took the order.</summary>
public sealed record PowerState(bool Accepted) : ControlMessage;

/// <summary>
/// The console PC's order, on the lock stream, to open <paramref name="Address"/> in the signed-in person's default
/// browser, also behind the lock screen or a broadcast. The agent PC opens only what <see cref="WebAddress.Check"/> accepts.
/// </summary>
public sealed record OpenWebsite(string Address) : ControlMessage;

/// <summary>The agent PC's answer to an <see cref="OpenWebsite"/> on the lock stream: whether Windows took the address.</summary>
public sealed record WebsiteState(bool Opened) : ControlMessage;

/// <summary>
/// The console PC's first message on the remote stream: from here it sees the agent PC's screen, with nothing shown
/// there to say so, and the agent PC reports on the same stream. Input and clipboard text wait for <see cref="TakeControl"/>.
/// </summary>
public sealed record StartViewing : ControlMessage;

/// <summary>On a remote stream that is viewing, the console PC asks to control the agent PC too; it answers Started or Refused, and a refusal ends the stream.</summary>
public sealed record TakeControl : ControlMessage;

/// <summary>What the agent PC reports about remote control.</summary>
public enum ControlStatus
{
    /// <summary>Viewing has begun, as the answer to <see cref="StartViewing"/>; control has begun, as the answer to <see cref="TakeControl"/>.</summary>
    Started,

    /// <summary>The agent PC will not be viewed or controlled now.</summary>
    Refused,

    /// <summary>Windows is showing a protected screen that the agent cannot join, so it cannot be shown or controlled.</summary>
    ProtectedScreen,

    /// <summary>After <see cref="ProtectedScreen"/>: the screen can be shown and controlled again.</summary>
    Desktop,
}

/// <summary>The agent PC's report on the remote stream.</summary>
public sealed record ControlState(ControlStatus Status) : ControlMessage;

public enum MouseButton { Left, Right, Middle, X1, X2 }

/// <summary>Moves the pointer to a place on the agent PC's main screen: 0 to 65535 on each axis, as <c>MOUSEEVENTF_ABSOLUTE</c> takes it.</summary>
public sealed record PointerMove(ushort X, ushort Y) : ControlMessage;

public sealed record PointerButton(MouseButton Button, bool Down) : ControlMessage;

/// <summary>A wheel turn of <paramref name="Delta"/> units (120 is one notch), sideways when <paramref name="Horizontal"/>.</summary>
public sealed record PointerWheel(int Delta, bool Horizontal) : ControlMessage;

public sealed record KeyInput(ushort VirtualKey, ushort ScanCode, bool Extended, bool Down) : ControlMessage;

/// <summary>Clipboard text, sent in either direction; at most <see cref="ControlLimits.MaxClipboardChars"/> characters.</summary>
public sealed record ClipboardText(string Text) : ControlMessage;

/// <summary>The console PC asks the agent PC's encoder for a key frame, after it has seen a gap in the control video.</summary>
public sealed record RequestKeyframe : ControlMessage;

/// <summary>
/// The console PC's first message on the update stream, which it opens right after connecting. The agent PC answers
/// with <see cref="AgentVersion"/>; later the console may offer a setup on the same stream. The update stream's
/// messages, their JSON names and fields, are fixed: any newer console must be able to update any agent that has them.
/// </summary>
public sealed record AskVersion : ControlMessage;

/// <summary>The agent PC's installed release version, such as <c>0.4.0</c> or <c>0.4.0-beta.1</c>.</summary>
public sealed record AgentVersion(string Version) : ControlMessage;

/// <summary>
/// A signed agent setup for <paramref name="Version"/>: <paramref name="Length"/> raw bytes follow this message at once.
/// <paramref name="Signature"/> is the project's signature on it (see <c>UpdateSignature</c>). Answered by one
/// <see cref="UpdateAnswer"/>.
/// </summary>
public sealed record OfferUpdate(string Version, long Length, byte[] Signature) : ControlMessage;

/// <summary>The agent PC's one answer to an <see cref="OfferUpdate"/>.</summary>
public sealed record UpdateAnswer(UpdateOutcome Outcome) : ControlMessage;
