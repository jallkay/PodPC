// Ported from Gumko/airpods-native-win (MIT), crates/airpods-hci-service/src/l2cap_mitm.rs
// (AAP handshake/feature/notification packets from crates/airpods-protocol/src/aap.rs).
//
// Bluetooth Classic HCI/ACL/L2CAP multiplexer that opens and maintains the Apple Accessory
// Protocol channel (L2CAP PSM 0x1001) to one pair of paired AirPods alongside Windows' own
// Bluetooth stack (BthPort.sys), which keeps owning the controller.
//
// Isolation guarantees (same as the Rust original):
//  - Only the ACL handle whose Connection_Complete carried the AirPods' BD_ADDR is inspected.
//    Every other connection (mice, keyboards, gamepads, LE) passes through untouched.
//  - Our channel uses the private local CID 0x7F01 (Windows allocates 0x0040..0x0FFF) and
//    signalling identifiers 0xE1..0xEF; only responses that are provably ours are swallowed.
//  - HCI_Number_Of_Completed_Packets credits for our injected ACL packets are removed, in
//    controller wire order, before the event reaches Windows, so Windows' flow control stays exact.
//  - Our L2CAP PDUs are never put inside a fragmented Windows PDU on the AirPods link
//    (and, through BeginWindowsTx returning false, Windows' never inside ours).
//
// Additions over the Rust original (all conservative):
//  - Windows' outstanding signalling request identifiers on the AirPods link are observed so
//    ours never reuse one, and an ambiguous Command Reject is left to Windows.
//  - HCI_Encryption_Change_v2 (0x59) is handled like Encryption_Change (0x08).
//  - SDP channels (PSM 0x0001) on the AirPods link are tracked for the SdpRewrite hook.
//  - Every public entry point is exception-safe: on an internal error the packet is forwarded
//    untouched and the error is logged.
//
// Threading: every public member takes lock(this) (re-entrant; the same lock the USB side holds).
// IHciSink callbacks are made while that lock is held, after the state change is complete; the
// sink must not block. C# 5 only.
using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

public sealed class L2capMitm : IHciMitm
{
    // ---------------------------------------------------------------- constants

    /// <summary>Private high local CID of our injected AAP L2CAP channel.</summary>
    public const ushort LocalAapCid = 0x7F01;
    /// <summary>Apple Accessory Protocol L2CAP PSM (4097).</summary>
    public const ushort AapPsm = 0x1001;
    /// <summary>SDP L2CAP PSM.</summary>
    public const ushort SdpPsm = 0x0001;
    /// <summary>Default controller ACL payload size for outbound fragmentation.</summary>
    public const int DefaultAclFragSize = 1020;
    /// <summary>Conservative default Classic ACL controller buffer count.</summary>
    public const int DefaultClassicMaxBuffers = 7;
    /// <summary>Inbound AAP frames kept for PopInboundAap before the oldest is dropped.</summary>
    public const int MaxInboundAapQueue = 1024;
    /// <summary>MTU we advertise in our Configuration Request.</summary>
    public const ushort OurMtu = 1024;

    const ushort SigCid = 0x0001;
    const byte FirstSigId = 0xE1;
    const byte LastSigId = 0xEF;

    // HCI event codes
    const byte EvtConnComplete = 0x03;
    const byte EvtConnRequest = 0x04;
    const byte EvtDisconnComplete = 0x05;
    const byte EvtEncryptionChange = 0x08;
    const byte EvtCommandComplete = 0x0E;
    const byte EvtNumCompletedPackets = 0x13;
    const byte EvtEncryptionChangeV2 = 0x59;

    // L2CAP signalling command codes
    const byte SigCmdReject = 0x01;
    const byte SigConnReq = 0x02;
    const byte SigConnRsp = 0x03;
    const byte SigConfReq = 0x04;
    const byte SigConfRsp = 0x05;
    const byte SigDisconnReq = 0x06;
    const byte SigDisconnRsp = 0x07;

    // AAP init packets (airpods-protocol/src/aap.rs)
    static readonly byte[] AapHandshake = { 0x00, 0x00, 0x04, 0x00, 0x01, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
    static readonly byte[] AapEnableFeatures = { 0x04, 0x00, 0x04, 0x00, 0x4D, 0x00, 0xFF, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };
    static readonly byte[] AapSubscribeNotifications = { 0x04, 0x00, 0x04, 0x00, 0x0F, 0x00, 0xFF, 0xFF, 0xFF, 0xFF };
    static readonly byte[] AapClaimConnection = { 0x04, 0x00, 0x04, 0x00, 0x09, 0x00, 0x06, 0x01, 0x00, 0x00, 0x00 };
    static readonly byte[] AapHandshakeAckPrefix = { 0x01, 0x00, 0x04, 0x00 };
    static readonly byte[] AapFeaturesAckPrefix = { 0x04, 0x00, 0x04, 0x00, 0x2B, 0x00 };
    static readonly byte[] AapHeader = { 0x04, 0x00, 0x04, 0x00 };

    enum L2State { Idle, WaitingForEncryption, ConnReqSent, Configuring, Open }
    enum AapStage { NotStarted, HandshakeSent, FeaturesSent, Subscribed }

    // Claim the audio route (control 0x06 = 1) as soon as the channel opens. Right for a single host; in
    // two-host mode (Apple Device ID) it would take the AirPods off the iPhone every time the link comes up,
    // so the service turns it off and the app claims only when the user switches to this PC.
    public bool ClaimOnOpen = true;
    enum Owner { Windows, Aap }
    enum LastTxKind { None, Target, OtherClassic, Untracked }

    // ---------------------------------------------------------------- state

    readonly byte[] targetBdAddr = new byte[6];   // HCI little-endian order
    ulong target;                                 // the pair AAP is spoken to
    ulong wanted;                                 // the pair the user picked: taken as soon as no other pair is linked
    HashSet<ulong> pods = new HashSet<ulong>();   // every AirPods pair Windows knows
    HashSet<ulong> protectedHid = new HashSet<ulong>();
    DateTime protectUntil = DateTime.MinValue, pairingUntil = DateTime.MinValue;
    readonly IHciSink sink;

    /// <summary>
    /// Optional SDP hook (null = off), e.g. SdpDid.Rewrite. Applied to Windows -> AirPods ACL
    /// on the AirPods' handle, on an SDP channel (PSM 0x0001) tracked from the signalling, for
    /// single-fragment L2CAP frames only. Input: the SDP PDU (L2CAP payload, from the PDU id
    /// byte). Output: a rewritten copy of the same length, or null for no change. The result is
    /// copied over the frame in place; any other length is ignored. Not applied in safe mode.
    /// Called with the MITM lock held.
    /// </summary>
    public Func<byte[], byte[]> SdpRewrite;

    bool safeMode;
    bool encrypted;
    int aclHandle = -1;

    L2State state = L2State.Idle;
    byte stSigId;              // ConnReqSent / Configuring: our pending request identifier
    ushort stRemoteCid;        // Configuring / Open
    bool stLocalCfgDone;       // Configuring
    bool stRemoteCfgDone;      // Configuring

    AapStage aapStage = AapStage.NotStarted;
    bool settingsBurstSeen;
    bool settingsReasked;
    byte nextSigId = FirstSigId;
    int aclFragSize = DefaultAclFragSize;
    int classicMaxBuffers = DefaultClassicMaxBuffers;

    // Bulk OUT submission order on the target handle (queued packets have no credit yet).
    readonly List<Owner> inFlight = new List<Owner>();
    // In-flight counts of the other Classic ACL handles (LE handles use a separate pool).
    readonly Dictionary<int, int> otherClassicInFlight = new Dictionary<int, int>();
    LastTxKind lastTx = LastTxKind.None;
    int lastTxHandle;
    // Remaining bytes of a Windows L2CAP PDU on the target handle; ours must not split it.
    int windowsFragmentRemaining;

    // RX reassembly of our CID / the signalling CID on the target handle.
    readonly List<byte> rxReassembly = new List<byte>();
    int rxExpectedTotalLen;
    ushort rxTargetCid;
    bool rxBufferingForUs;

    int leScanEnabled = -1;
    int lastDisconnectReason = -1;
    bool pendingIncomingAcl;

    readonly Queue<byte[]> txQueue = new Queue<byte[]>();
    readonly Queue<byte[]> inboundAap = new Queue<byte[]>();
    long packetsRx;
    long packetsTx;

    // Observed signalling on the target link.
    readonly HashSet<byte> winOutstandingSigIds = new HashSet<byte>();
    readonly HashSet<ushort> sdpWinPendingScids = new HashSet<ushort>();     // Windows' CIDs of its SDP ConnReqs
    readonly HashSet<ushort> sdpRemotePendingScids = new HashSet<ushort>();  // AirPods' CIDs of their SDP ConnReqs
    readonly Dictionary<ushort, ushort> sdpChannels = new Dictionary<ushort, ushort>(); // Windows CID -> AirPods CID

    // Deferred sink notifications.
    int depth;
    readonly Queue<Action> notes = new Queue<Action>();
    bool pubOpen;
    int pubHandle = -1;
    bool pubSafe;
    int pubReason = -1;

    // ---------------------------------------------------------------- construction

    /// <param name="targetBdAddr">AirPods BD_ADDR as a 48-bit value, e.g. 0xA1B2C3D4E5F6 for A1:B2:C3:D4:E5:F6.</param>
    public L2capMitm(ulong targetBdAddr, IHciSink sink)
    {
        this.sink = sink;
        SetTarget(targetBdAddr);
        pods.Add(targetBdAddr);
    }

    // HCI carries BD_ADDR little-endian: least significant byte first.
    void SetTarget(ulong a)
    {
        target = a;
        for (int i = 0; i < 6; i++) targetBdAddr[i] = (byte)(a >> (8 * i));
    }

    // ---------------------------------------------------------------- several pairs
    // Only one pair is followed at a time. Which one: the pair that connects while no other is linked, or the pair
    // the user picked. A second pair that connects meanwhile is left to Windows, like any other headphones.

    public ulong Target { get { Enter(); try { return target; } finally { Leave(); } } }

    public void SetPods(IEnumerable<ulong> all)
    {
        Enter();
        try { pods.UnionWith(all); }        // only ever added to: while the adapter moves, Windows shows some of them or none
        finally { Leave(); }
    }

    public bool Prefer(ulong address)
    {
        Enter();
        try
        {
            if (!pods.Contains(address)) return false;
            wanted = address;
            if (aclHandle < 0) Retarget(address, "picked");
            return true;
        }
        finally { Leave(); }
    }

    public void Pairing(int seconds)
    {
        Enter();
        try { pairingUntil = DateTime.UtcNow.AddSeconds(seconds); }
        finally { Leave(); }
    }

    public void ProtectAtStart(IEnumerable<ulong> hid)
    {
        Enter();
        try { protectedHid = new HashSet<ulong>(hid); }
        finally { Leave(); }
    }

    // Only while no pair is linked: everything we track belongs to one link.
    void Retarget(ulong a, string why)
    {
        if (a == target || aclHandle >= 0) return;
        SetTarget(a);
        ResetLinkCore();
        Log("now following another pair of AirPods (" + why + ")");
        if (sink != null) notes.Enqueue(delegate { sink.PodChanged(a); });
    }

    static ulong AddrAt(byte[] b, int off)
    {
        ulong a = 0;
        for (int i = 5; i >= 0; i--) a = a << 8 | b[off + i];
        return a;
    }

    // ---------------------------------------------------------------- locking / notifications

    void Enter() { Monitor.Enter(this); depth++; }

    void Leave()
    {
        try { if (depth == 1) Flush(); }
        finally { depth--; Monitor.Exit(this); }
    }

    void Flush()
    {
        for (int round = 0; round < 32; round++)
        {
            bool open = state == L2State.Open;
            if (open != pubOpen || aclHandle != pubHandle || safeMode != pubSafe || lastDisconnectReason != pubReason)
            {
                pubOpen = open; pubHandle = aclHandle; pubSafe = safeMode; pubReason = lastDisconnectReason;
                if (sink != null) notes.Enqueue(delegate { sink.StatusChanged(); });
            }
            if (notes.Count == 0) return;
            while (notes.Count > 0)
            {
                Action a = notes.Dequeue();
                try { a(); } catch (Exception) { }
            }
        }
    }

    void Log(string line)
    {
        if (sink == null) return;
        string l = "[l2cap-mitm] " + line;
        notes.Enqueue(delegate { sink.Log(l); });
    }

    void LogException(string where, Exception ex)
    {
        Log("EXCEPTION in " + where + ": " + ex.GetType().Name + ": " + ex.Message);
    }

    // ---------------------------------------------------------------- simple accessors

    public bool IsSafeMode { get { Enter(); try { return safeMode; } finally { Leave(); } } }
    public bool IsAapOpen { get { Enter(); try { return state == L2State.Open; } finally { Leave(); } } }
    public int AclHandle { get { Enter(); try { return aclHandle; } finally { Leave(); } } }
    public int LeScanEnabled { get { Enter(); try { return leScanEnabled; } finally { Leave(); } } }
    public int LastDisconnectReason { get { Enter(); try { return lastDisconnectReason; } finally { Leave(); } } }
    public long PacketsRx { get { Enter(); try { return packetsRx; } finally { Leave(); } } }
    public long PacketsTx { get { Enter(); try { return packetsTx; } finally { Leave(); } } }

    public bool TakeIncomingAclRequest()
    {
        Enter();
        try { bool v = pendingIncomingAcl; pendingIncomingAcl = false; return v; }
        finally { Leave(); }
    }

    public int TotalClassicInFlight()
    {
        Enter();
        try { return TotalClassicInFlightCore(); }
        finally { Leave(); }
    }

    int TotalClassicInFlightCore()
    {
        int n = inFlight.Count;
        foreach (int c in otherClassicInFlight.Values) n += c;
        return n;
    }

    public bool HasPendingAapTx()
    {
        Enter();
        try { return txQueue.Count > 0 && windowsFragmentRemaining == 0; }
        finally { Leave(); }
    }

    public bool AtClassicCreditCap()
    {
        Enter();
        try { return AtCapCore(); }
        finally { Leave(); }
    }

    bool AtCapCore() { return TotalClassicInFlightCore() >= classicMaxBuffers; }

    // Safety valve for a ledger that drifted (a completion we never saw): forget what we think is in flight.
    public void ClearCreditLedger()
    {
        Enter();
        try
        {
            Log("credit ledger cleared: " + TotalClassicInFlightCore() + " packets were still counted in flight");
            inFlight.Clear();
            foreach (int h in new List<int>(otherClassicInFlight.Keys)) otherClassicInFlight[h] = 0;
        }
        finally { Leave(); }
    }

    public bool NextIsContinuation()
    {
        Enter();
        try { return NextIsContinuationCore(); }
        finally { Leave(); }
    }

    bool NextIsContinuationCore()
    {
        if (txQueue.Count == 0) return false;
        byte[] acl = txQueue.Peek();
        return (acl[1] & 0x30) == 0x10;
    }

    public byte[] PopInboundAap()
    {
        Enter();
        try { return inboundAap.Count > 0 ? inboundAap.Dequeue() : null; }
        finally { Leave(); }
    }

    // ---------------------------------------------------------------- safe mode / service side

    public void SetSafeMode(bool enabled)
    {
        Enter();
        try
        {
            if (safeMode == enabled) return;
            safeMode = enabled;
            if (enabled)
            {
                Log("safe mode on: closing AAP channel, passing everything through");
                DisconnectAapCleanlyCore();
            }
            else if (encrypted && aclHandle >= 0)
            {
                // The ACL can stay encrypted throughout safe mode; Windows will not generate
                // another Encryption_Change just because we resumed.
                Log("safe mode off: reopening AAP channel");
                InitiateL2capAap(aclHandle);
            }
            else
            {
                Log("safe mode off");
            }
        }
        catch (Exception ex) { LogException("SetSafeMode", ex); }
        finally { Leave(); }
    }

    public string QueueAapPayload(byte[] aap)
    {
        Enter();
        try
        {
            if (safeMode) return "Safe/Game Mode is active";
            if (aclHandle < 0 || state != L2State.Open) return "AAP L2CAP 0x1001 channel is not open";
            if (aap == null) return "AAP payload is null";
            if (aap.Length > 0xFFFF) return "AAP payload exceeds the L2CAP length field";
            EnqueueL2capPdu(aclHandle, stRemoteCid, aap);
            packetsTx++;
            return null;
        }
        catch (Exception ex) { LogException("QueueAapPayload", ex); return "internal error: " + ex.Message; }
        finally { Leave(); }
    }

    public void DisconnectAapCleanly()
    {
        Enter();
        try { DisconnectAapCleanlyCore(); }
        catch (Exception ex) { LogException("DisconnectAapCleanly", ex); }
        finally { Leave(); }
    }

    void DisconnectAapCleanlyCore()
    {
        if (aclHandle >= 0 && state == L2State.Open)
        {
            byte id = AllocSigId();
            byte[] body = new byte[8];
            body[0] = SigDisconnReq; body[1] = id;
            Put16(body, 2, 4);
            Put16(body, 4, stRemoteCid);
            Put16(body, 6, LocalAapCid);
            EnqueueL2capPdu(aclHandle, SigCid, body);
            Log("AAP channel: Disconnection Request sent");
        }
        state = L2State.Idle;
        aapStage = AapStage.NotStarted;
        settingsBurstSeen = false;
        settingsReasked = false;
        rxReassembly.Clear();
        rxBufferingForUs = false;
    }

    // ---------------------------------------------------------------- HCI commands

    public void OnHciCommand(byte[] cmd)
    {
        Enter();
        try
        {
            if (cmd == null || cmd.Length < 3) return;
            int opcode = U16(cmd, 0);
            int plen = cmd[2];
            if (cmd.Length < 3 + plen) return;
            // HCI_LE_Set_Scan_Enable (0x200C) / HCI_LE_Set_Extended_Scan_Enable (0x2042)
            if ((opcode == 0x200C || opcode == 0x2042) && plen > 0)
                leScanEnabled = cmd[3] != 0 ? 1 : 0;
        }
        catch (Exception ex) { LogException("OnHciCommand", ex); }
        finally { Leave(); }
    }

    // Softens Windows' 50-100% duty-cycle LE scan parameters (0x2041 / 0x200B) so the radio is
    // not starved during Classic audio. No-op in safe mode. Returns true if cmd was modified.
    // ---- page throttle
    // Behind the proxy, Windows sees a new adapter with fresh copies of every paired device and keeps paging
    // the ones that are switched off, back to back (5.12 s per attempt). Paging takes the radio away from the
    // AirPods' link: their replies stall for seconds, the controller stops taking ACL writes and Windows drops
    // the connection. So a page to another device is made to fail at once (reserved Page_Scan_Repetition_Mode
    // and Allow_Role_Switch: the controller answers Command Status 0x12, which Windows treats as a failed
    // attempt) while the AirPods are connected or being paged, and when that device already failed to answer
    // within the last minute. Every device still gets one real attempt a minute; devices that connect to the
    // PC themselves are not affected.
    readonly Dictionary<string, DateTime> pageFailedAt = new Dictionary<string, DateTime>();
    readonly Dictionary<string, DateTime> pageThrottleLogged = new Dictionary<string, DateTime>();
    DateTime airpodsPageAt = DateTime.MinValue;
    public bool ThrottleOtherPages = true;

    static string AddrKey(byte[] b, int off)
    {
        var sb = new StringBuilder(17);
        for (int i = 5; i >= 0; i--) { sb.Append(b[off + i].ToString("X2")); if (i > 0) sb.Append(':'); }
        return sb.ToString();
    }

    bool ThrottlePage(byte[] cmd, int p)
    {
        DateTime now = DateTime.UtcNow;
        ulong to = AddrAt(cmd, p);
        if (AddrMatches(cmd, p) || (to == wanted && pods.Contains(to))) { airpodsPageAt = now; return false; }
        if (!ThrottleOtherPages) return false;
        if (now < pairingUntil && !pageFailedAt.ContainsKey(AddrKey(cmd, p))) return false;       // the new device; not the ones known to be off
        // On a new adapter Windows makes one first connection to a controller or keyboard, and forgets the device if it
        // fails: never make that one fail.
        if (now < protectUntil && protectedHid.Contains(to)) return false;
        string key = AddrKey(cmd, p);
        DateTime f;
        bool airpodsBusy = aclHandle >= 0 || (now - airpodsPageAt).TotalSeconds < 6;
        bool recentFail = pageFailedAt.TryGetValue(key, out f) && (now - f).TotalSeconds < 60;
        if (!airpodsBusy && !recentFail) return false;
        cmd[p + 8] = 0xFF;    // Page_Scan_Repetition_Mode: reserved
        cmd[p + 12] = 0xFF;   // Allow_Role_Switch: reserved
        DateTime l;
        if (!pageThrottleLogged.TryGetValue(key, out l) || (now - l).TotalSeconds > 60)
        {
            pageThrottleLogged[key] = now;
            Log("page to " + key + " made to fail at once (" + (airpodsBusy ? "AirPods link busy" : "it did not answer within the last minute") + ")");
        }
        return true;
    }

    public bool RewriteHciCommand(byte[] cmd)
    {
        Enter();
        try
        {
            if (safeMode || cmd == null || cmd.Length < 3) return false;
            int opcode = U16(cmd, 0);
            int plen = cmd[2];
            if (cmd.Length < 3 + plen) return false;
            const int p = 3; // params offset

            if (opcode == 0x0405 && plen >= 13) return ThrottlePage(cmd, p);

            if (opcode == 0x2041 && plen >= 8)
            {
                // HCI_LE_Set_Extended_Scan_Parameters
                int phyCount = BitCount(cmd[p + 2] & 0x05);
                if (phyCount == 0 || plen < 3 + phyCount * 5) return false;
                bool changed = false;
                for (int i = 0; i < phyCount; i++)
                {
                    int b = p + 3 + i * 5;
                    int interval = U16(cmd, b + 1);
                    int window = U16(cmd, b + 3);
                    if (interval <= 0x0030 && Math.Min(window * 2, 0xFFFF) >= interval)
                    {
                        byte newType; int newInterval, newWindow;
                        if (aclHandle >= 0) { newType = 0x00; newInterval = 0x00A0; newWindow = 0x0014; }
                        else { newType = cmd[b]; newInterval = 0x0060; newWindow = 0x0018; }
                        cmd[b] = newType;
                        Put16(cmd, b + 1, newInterval);
                        Put16(cmd, b + 3, newWindow);
                        changed = true;
                    }
                }
                return changed;
            }
            if (opcode == 0x200B && plen == 7)
            {
                // HCI_LE_Set_Scan_Parameters (legacy)
                int interval = U16(cmd, p + 1);
                int window = U16(cmd, p + 3);
                if (interval <= 0x0030 && Math.Min(window * 2, 0xFFFF) >= interval)
                {
                    byte newType; int newInterval, newWindow;
                    if (aclHandle >= 0) { newType = 0x00; newInterval = 0x00A0; newWindow = 0x0014; }
                    else { newType = cmd[p]; newInterval = 0x0060; newWindow = 0x0018; }
                    cmd[p] = newType;
                    Put16(cmd, p + 1, newInterval);
                    Put16(cmd, p + 3, newWindow);
                    return true;
                }
                return false;
            }
            return false;
        }
        catch (Exception ex) { LogException("RewriteHciCommand", ex); return false; }
        finally { Leave(); }
    }

    // ---------------------------------------------------------------- HCI events

    public MitmEventAction OnHciEvent(byte[] evt)
    {
        Enter();
        try { return HandleEvent(evt); }
        catch (Exception ex) { LogException("OnHciEvent", ex); return MitmEventAction.Forward(evt ?? new byte[0]); }
        finally { Leave(); }
    }

    MitmEventAction HandleEvent(byte[] evt)
    {
        if (evt == null) return MitmEventAction.Forward(new byte[0]);
        if (evt.Length < 2) return MitmEventAction.Forward(evt);
        byte code = evt[0];
        int plen = evt[1];
        if (evt.Length < 2 + plen) return MitmEventAction.Forward(evt);
        const int p = 2;

        switch (code)
        {
            case EvtConnRequest:
                if (plen >= 10)
                {
                    // [bd_addr(6 LE), class_of_device(3), link_type(1: 0x01 = ACL)]
                    if (AddrMatches(evt, p) && evt[p + 9] == 0x01 && aclHandle < 0)
                    {
                        pendingIncomingAcl = true;
                        Log("incoming ACL Connection_Request from the AirPods");
                        if (sink != null) notes.Enqueue(delegate { sink.IncomingAcl(); });
                    }
                }
                return MitmEventAction.Forward(evt);

            case EvtConnComplete:
                if (plen >= 11)
                {
                    // [status, handle(2), bd_addr(6), link_type, encryption_enabled]
                    int status = evt[p];
                    int handle = U16(evt, p + 1) & 0x0FFF;
                    int linkType = evt[p + 9];
                    if (status == 0x04 && !AddrMatches(evt, p + 3)) pageFailedAt[AddrKey(evt, p + 3)] = DateTime.UtcNow;
                    if (status == 0 && linkType == 0x01)
                    {
                        ulong who = AddrAt(evt, p + 3);
                        if (aclHandle < 0 && who != target && pods.Contains(who)) Retarget(who, "it connected");
                        if (AddrMatches(evt, p + 3))
                        {
                            otherClassicInFlight.Remove(handle);
                            ResetLinkCore();
                            lastDisconnectReason = -1;
                            aclHandle = handle;
                            state = L2State.WaitingForEncryption;
                            bool enc = evt[p + 10] != 0;
                            encrypted = enc;
                            Log("AirPods ACL connected, handle 0x" + handle.ToString("X3") + (enc ? " (encrypted)" : ""));
                            if (enc && !safeMode) InitiateL2capAap(handle);
                        }
                        else
                        {
                            otherClassicInFlight[handle] = 0;
                        }
                    }
                }
                return MitmEventAction.Forward(evt);

            case EvtEncryptionChange:
            case EvtEncryptionChangeV2:
                if (plen >= 4)
                {
                    // [status, handle(2), encryption_enabled(, key_size for v2)]
                    int status = evt[p];
                    int handle = U16(evt, p + 1) & 0x0FFF;
                    bool enc = evt[p + 3] != 0;
                    if (status == 0 && aclHandle == handle) encrypted = enc;
                    if (status == 0 && enc && aclHandle == handle
                        && (state == L2State.WaitingForEncryption || state == L2State.Idle)
                        && !safeMode)
                    {
                        InitiateL2capAap(handle);
                    }
                }
                return MitmEventAction.Forward(evt);

            case EvtDisconnComplete:
                if (plen >= 4)
                {
                    int status = evt[p];
                    int handle = U16(evt, p + 1) & 0x0FFF;
                    int reason = evt[p + 3];
                    if (status == 0)
                    {
                        if (aclHandle == handle)
                        {
                            lastDisconnectReason = reason;
                            Log("AirPods ACL disconnected, reason 0x" + reason.ToString("X2"));
                            ResetLinkCore();
                            if (wanted != 0 && wanted != target && pods.Contains(wanted)) Retarget(wanted, "picked");
                        }
                        else
                        {
                            otherClassicInFlight.Remove(handle);
                        }
                    }
                }
                return MitmEventAction.Forward(evt);

            case EvtCommandComplete:
                // Successful HCI_Reset (0x0C03): all handles are gone, LE scanning is off.
                if (plen == 4 && evt[p + 1] == 0x03 && evt[p + 2] == 0x0C && evt[p + 3] == 0)
                {
                    otherClassicInFlight.Clear();
                    if (leScanEnabled >= 0) leScanEnabled = 0;
                    ResetLinkCore();
                    protectUntil = DateTime.UtcNow.AddSeconds(45);
                    Log("HCI_Reset completed: link state cleared");
                    return MitmEventAction.Forward(evt);
                }
                // Successful HCI_Read_Buffer_Size (0x1005): Classic ACL MTU and buffer count.
                if (plen >= 9 && evt[p + 1] == 0x05 && evt[p + 2] == 0x10 && evt[p + 3] == 0)
                {
                    int aclMtu = U16(evt, p + 4);
                    int aclPkts = U16(evt, p + 7);
                    if (aclMtu >= 27) aclFragSize = Math.Min(aclMtu, DefaultAclFragSize);
                    if (aclPkts > 0) classicMaxBuffers = aclPkts;
                    Log("controller ACL buffers: mtu " + aclMtu + ", count " + aclPkts);
                    return MitmEventAction.Forward(evt);
                }
                return MitmEventAction.Forward(evt);

            case EvtNumCompletedPackets:
                if (plen >= 1 && (inFlight.Count > 0 || otherClassicInFlight.Count > 0))
                    return ReconcileCompletedPackets(evt);
                return MitmEventAction.Forward(evt);

            default:
                return MitmEventAction.Forward(evt);
        }
    }

    // Removes our injected packets' credits from HCI_Number_Of_Completed_Packets and tracks
    // completions of the other Classic handles. Pairs are (handle, count) interleaved.
    MitmEventAction ReconcileCompletedPackets(byte[] evt)
    {
        int paramsLen = evt.Length - 2;
        int numHandles = evt[2];
        if (numHandles == 0 || paramsLen != evt[1] || paramsLen != 1 + numHandles * 4)
            return MitmEventAction.Forward(evt);

        List<byte> rebuilt = new List<byte>(evt.Length);
        rebuilt.Add(EvtNumCompletedPackets); rebuilt.Add(1); rebuilt.Add(0);
        for (int i = 0; i < numHandles; i++)
        {
            int o = 3 + i * 4;
            int handle = U16(evt, o) & 0x0FFF;
            int count = U16(evt, o + 2);
            int other;
            if (aclHandle >= 0 && handle == aclHandle && count > 0)
            {
                int tracked = Math.Min(inFlight.Count, count);
                for (int k = 0; k < tracked; k++)
                    if (inFlight[k] == Owner.Aap) count--;
                inFlight.RemoveRange(0, tracked);
                if (count == 0) continue;
            }
            else if (otherClassicInFlight.TryGetValue(handle, out other))
            {
                otherClassicInFlight[handle] = Math.Max(0, other - count);
            }
            rebuilt.Add(evt[o]); rebuilt.Add(evt[o + 1]);
            rebuilt.Add((byte)count); rebuilt.Add((byte)(count >> 8));
            rebuilt[1] = (byte)(rebuilt[1] + 4);
            rebuilt[2] = (byte)(rebuilt[2] + 1);
        }
        if (rebuilt[2] == 0) return MitmEventAction.Consume();
        byte[] outEvt = rebuilt.ToArray();
        if (SameBytes(outEvt, evt)) return MitmEventAction.Forward(evt);
        return MitmEventAction.Forward(outEvt);
    }

    // ---------------------------------------------------------------- ACL RX

    public MitmAclRxAction OnAclRx(byte[] acl)
    {
        Enter();
        try { TraceSig("rx", acl); return HandleAclRx(acl); }
        catch (Exception ex)
        {
            LogException("OnAclRx", ex);
            rxReassembly.Clear();
            rxBufferingForUs = false;
            return MitmAclRxAction.Forward();
        }
        finally { Leave(); }
    }

    MitmAclRxAction HandleAclRx(byte[] acl)
    {
        if (acl == null || acl.Length < 4) return MitmAclRxAction.Forward();
        if (safeMode)
        {
            ObserveRxPassively(acl);
            return MitmAclRxAction.Forward();
        }
        if (aclHandle < 0) return MitmAclRxAction.Forward();
        int target = aclHandle;

        int handleFlags = U16(acl, 0);
        int handle = handleFlags & 0x0FFF;
        if (handle != target) return MitmAclRxAction.Forward();

        int pb = (handleFlags >> 12) & 0x03;
        int dataLen = U16(acl, 2);
        if (acl.Length < 4 + dataLen) return MitmAclRxAction.Forward();
        const int pay = 4; // payload offset, length dataLen

        if (pb == 0x02)
        {
            // A fresh start invalidates any truncated PDU; otherwise a continuation on a Windows
            // channel could be consumed as the tail of an old AAP frame.
            rxBufferingForUs = false;
            rxReassembly.Clear();
            if (dataLen < 4) return MitmAclRxAction.Forward();
            int l2len = U16(acl, pay);
            ushort cid = (ushort)U16(acl, pay + 2);
            int bodyOff = pay + 4;
            int bodyLen = dataLen - 4;

            if (cid == LocalAapCid)
            {
                if (bodyLen >= l2len)
                {
                    HandleInboundAapFrame(Slice(acl, bodyOff, l2len));
                }
                else
                {
                    AppendRx(acl, bodyOff, bodyLen);
                    rxExpectedTotalLen = l2len;
                    rxTargetCid = cid;
                    rxBufferingForUs = true;
                }
                return MitmAclRxAction.Consume();
            }

            if (cid == SigCid)
            {
                if (bodyLen >= l2len)
                    return ProcessSignalingPdu(target, Slice(acl, bodyOff, l2len), false);
                AppendRx(acl, bodyOff, bodyLen);
                rxExpectedTotalLen = l2len;
                rxTargetCid = cid;
                rxBufferingForUs = true;
                return MitmAclRxAction.Consume();
            }

            if (sdpChannels.ContainsKey(cid) && dataLen > 4)
                Log("[sdp rx] PDU 0x" + acl[pay + 4].ToString("X2") + ", " + l2len + " bytes: " + HexHead(acl, pay + 4, Math.Min(l2len, 28)));
            // ---- SDP hook (RX, AirPods -> Windows): not applied ----
            // sdpChannels.ContainsKey(cid) identifies the AirPods' SDP PDUs to Windows here.
            // SdpRewrite is deliberately applied only in the Windows -> AirPods direction
            // (BeginWindowsTx), so these are forwarded untouched.
            return MitmAclRxAction.Forward();
        }

        if (pb == 0x01 && rxBufferingForUs)
        {
            AppendRx(acl, pay, dataLen);
            if (rxReassembly.Count >= rxExpectedTotalLen)
            {
                byte[] complete = rxReassembly.GetRange(0, rxExpectedTotalLen).ToArray();
                rxReassembly.RemoveRange(0, rxExpectedTotalLen);
                rxBufferingForUs = false;
                if (rxTargetCid == LocalAapCid)
                    HandleInboundAapFrame(complete);
                else if (rxTargetCid == SigCid)
                    return ProcessSignalingPdu(target, complete, true);
            }
            return MitmAclRxAction.Consume();
        }

        return MitmAclRxAction.Forward();
    }

    void AppendRx(byte[] src, int off, int len)
    {
        for (int i = 0; i < len; i++) rxReassembly.Add(src[off + i]);
    }

    // Safe mode: forward everything, but keep the observed signalling (Windows' outstanding
    // identifiers, SDP channels) current. Only complete single-fragment signalling PDUs.
    void ObserveRxPassively(byte[] acl)
    {
        if (aclHandle < 0) return;
        int handleFlags = U16(acl, 0);
        if ((handleFlags & 0x0FFF) != aclHandle || ((handleFlags >> 12) & 3) != 0x02) return;
        int dataLen = U16(acl, 2);
        if (acl.Length < 4 + dataLen || dataLen < 4) return;
        int l2len = U16(acl, 4);
        if (U16(acl, 6) != SigCid || dataLen - 4 < l2len) return;
        int off = 8, end = 8 + l2len;
        while (off + 4 <= end)
        {
            int n = U16(acl, off + 2);
            if (off + 4 + n > end) break;
            ObserveRemoteSig(acl[off], acl[off + 1], acl, off + 4, n);
            off += 4 + n;
        }
    }

    // Iterates every command in a CID 0x0001 signalling PDU (several may be packed into one PDU).
    // Consumes ours; if any of Windows' were packed with ours (or the PDU had to be reassembled),
    // forwards a rebuilt single-fragment PDU carrying only Windows' commands.
    MitmAclRxAction ProcessSignalingPdu(int handle, byte[] sig, bool wasReassembled)
    {
        int offset = 0;
        bool consumedAny = false;
        List<byte> windowsCmds = new List<byte>();

        while (offset < sig.Length)
        {
            if (offset + 4 > sig.Length)
            {
                AddRange(windowsCmds, sig, offset, sig.Length - offset);
                break;
            }
            byte code = sig[offset];
            byte id = sig[offset + 1];
            int cmdLen = U16(sig, offset + 2);
            if (offset + 4 + cmdLen > sig.Length)
            {
                AddRange(windowsCmds, sig, offset, sig.Length - offset);
                break;
            }
            if (MaybeHandleSignalingCmd(handle, code, id, sig, offset + 4, cmdLen))
            {
                consumedAny = true;
            }
            else
            {
                ObserveRemoteSig(code, id, sig, offset + 4, cmdLen);
                AddRange(windowsCmds, sig, offset, 4 + cmdLen);
            }
            offset += 4 + cmdLen;
        }

        if (!consumedAny)
        {
            if (wasReassembled)
            {
                byte[] w = windowsCmds.ToArray();
                return MitmAclRxAction.Rebuilt(BuildAclL2capRx(handle, SigCid, w, 0, w.Length));
            }
            return MitmAclRxAction.Forward();
        }
        if (windowsCmds.Count == 0) return MitmAclRxAction.Consume();
        byte[] wc = windowsCmds.ToArray();
        return MitmAclRxAction.Rebuilt(BuildAclL2capRx(handle, SigCid, wc, 0, wc.Length));
    }

    // Returns true if the command is ours (and has been handled), false if it belongs to Windows.
    bool MaybeHandleSignalingCmd(int handle, byte code, byte id, byte[] b, int d, int n)
    {
        switch (code)
        {
            case SigCmdReject:
            {
                bool idMatches = (state == L2State.ConnReqSent || state == L2State.Configuring) && id == stSigId;
                bool mentionsOurCid = n >= 6 && U16(b, d) == 0x0002
                    && (U16(b, d + 2) == LocalAapCid || U16(b, d + 4) == LocalAapCid);
                if (mentionsOurCid || (idMatches && !winOutstandingSigIds.Contains(id)))
                {
                    Log("AAP channel: Command Reject (reason 0x" + (n >= 2 ? U16(b, d).ToString("X4") : "????") + ")");
                    state = L2State.Idle;
                    return true;
                }
                if (idMatches)
                    Log("Command Reject with identifier 0x" + id.ToString("X2") + " is ambiguous (Windows has the same identifier outstanding); left to Windows");
                return false;
            }

            case SigConnRsp:
            {
                if (n < 8) return false;
                ushort dcid = (ushort)U16(b, d);
                ushort scid = (ushort)U16(b, d + 2);
                int result = U16(b, d + 4);
                if (scid != LocalAapCid) return false;
                if (state == L2State.ConnReqSent && id == stSigId)
                {
                    if (result == 0x0000)
                    {
                        // Connected: send our Configuration Request (MTU = 1024).
                        byte cfgId = AllocSigId();
                        byte[] cfg = new byte[12];
                        cfg[0] = SigConfReq; cfg[1] = cfgId;
                        Put16(cfg, 2, 8);
                        Put16(cfg, 4, dcid);
                        Put16(cfg, 6, 0);          // flags
                        cfg[8] = 0x01;             // option: MTU
                        cfg[9] = 0x02;             // option length
                        Put16(cfg, 10, OurMtu);
                        EnqueueL2capPdu(handle, SigCid, cfg);
                        state = L2State.Configuring;
                        stRemoteCid = dcid;
                        stLocalCfgDone = false;
                        stRemoteCfgDone = false;
                        stSigId = cfgId;
                        Log("AAP channel: connected (remote CID 0x" + dcid.ToString("X4") + "), configuring");
                    }
                    else if (result == 0x0001)
                    {
                        // Pending (authentication/authorization): wait for the final response.
                    }
                    else
                    {
                        Log("AAP channel: Connection Response refused, result 0x" + result.ToString("X4"));
                        state = L2State.Idle;
                    }
                }
                return true;
            }

            case SigConfReq:
            {
                if (n < 4) return false;
                ushort dcid = (ushort)U16(b, d);
                if (dcid != LocalAapCid) return false;
                if (state == L2State.Configuring)
                {
                    byte[] rsp = new byte[10];
                    rsp[0] = SigConfRsp; rsp[1] = id;
                    Put16(rsp, 2, 6);
                    Put16(rsp, 4, stRemoteCid);
                    Put16(rsp, 6, 0);   // flags
                    Put16(rsp, 8, 0);   // result = success
                    EnqueueL2capPdu(handle, SigCid, rsp);
                    if (stLocalCfgDone) EnterOpenState(handle, stRemoteCid);
                    else stRemoteCfgDone = true;
                }
                return true;
            }

            case SigConfRsp:
            {
                if (n < 6) return false;
                ushort scid = (ushort)U16(b, d);
                int result = U16(b, d + 4);
                if (scid != LocalAapCid) return false;
                if (state == L2State.Configuring && id == stSigId)
                {
                    if (result == 0)
                    {
                        if (stRemoteCfgDone) EnterOpenState(handle, stRemoteCid);
                        else stLocalCfgDone = true;
                    }
                    else
                    {
                        Log("AAP channel: Configuration Response refused, result 0x" + result.ToString("X4"));
                        state = L2State.Idle;
                    }
                }
                return true;
            }

            case SigDisconnReq:
            {
                if (n < 4) return false;
                ushort dcid = (ushort)U16(b, d);
                ushort scid = (ushort)U16(b, d + 2);
                if (dcid != LocalAapCid) return false;
                byte[] rsp = new byte[8];
                rsp[0] = SigDisconnRsp; rsp[1] = id;
                Put16(rsp, 2, 4);
                Put16(rsp, 4, dcid);
                Put16(rsp, 6, scid);
                EnqueueL2capPdu(handle, SigCid, rsp);
                Log("AAP channel: closed by the AirPods");
                state = L2State.Idle;
                aapStage = AapStage.NotStarted;
                settingsBurstSeen = false;
                settingsReasked = false;
                return true;
            }

            case SigDisconnRsp:
            {
                if (n < 4) return false;
                // DisconnectAapCleanly already went Idle; a late response must not close a new
                // session on the same ACL.
                return U16(b, d + 2) == LocalAapCid;
            }

            default:
                return false;
        }
    }

    void EnterOpenState(int handle, ushort remoteCid)
    {
        state = L2State.Open;
        stRemoteCid = remoteCid;
        aapStage = AapStage.HandshakeSent;
        // Stage 1: only the Handshake; Features follow its ACK (01 00 04 00), and the
        // notification subscription follows the Features ACK (04 00 04 00 2B 00).
        EnqueueL2capPdu(handle, remoteCid, AapHandshake);
        packetsTx++;
        Log("AAP channel open: Handshake sent");
    }

    void HandleInboundAapFrame(byte[] aap)
    {
        packetsRx++;

        if (aclHandle >= 0 && state == L2State.Open)
        {
            int handle = aclHandle;
            ushort remoteCid = stRemoteCid;
            if (aapStage == AapStage.HandshakeSent && StartsWith(aap, AapHandshakeAckPrefix))
            {
                Log("Handshake ACK received: sending Features (0x4D)");
                EnqueueL2capPdu(handle, remoteCid, AapEnableFeatures);
                packetsTx++;
                aapStage = AapStage.FeaturesSent;
            }
            else if (aapStage == AapStage.FeaturesSent && StartsWith(aap, AapFeaturesAckPrefix))
            {
                Log("Features ACK received: subscribing to notifications (0x0F)" + (ClaimOnOpen ? " + claiming connection" : ""));
                EnqueueL2capPdu(handle, remoteCid, AapSubscribeNotifications);
                if (ClaimOnOpen) EnqueueL2capPdu(handle, remoteCid, AapClaimConnection);
                packetsTx += ClaimOnOpen ? 2 : 1;
                aapStage = AapStage.Subscribed;
            }
            else if (aapStage == AapStage.Subscribed && aap.Length >= 6 && StartsWith(aap, AapHeader))
            {
                int opcode = U16(aap, 4);
                if (opcode == 0x0009 || opcode == 0x001D)
                {
                    settingsBurstSeen = true;
                }
                else if (opcode == 0x0006 && !settingsBurstSeen && !settingsReasked
                    && aap.Length >= 8 && (aap[6] == 0x00 || aap[7] == 0x00))
                {
                    // Some AirPods hold back the initial 0x1D + 0x09 burst while both buds are in
                    // the case; re-ask once as soon as a bud goes in an ear.
                    settingsReasked = true;
                    EnqueueL2capPdu(handle, remoteCid, AapSubscribeNotifications);
                    if (ClaimOnOpen) EnqueueL2capPdu(handle, remoteCid, AapClaimConnection);
                    packetsTx += ClaimOnOpen ? 2 : 1;
                    Log("first in-ear before the settings burst: re-subscribing once");
                }
            }
        }

        while (inboundAap.Count >= MaxInboundAapQueue) inboundAap.Dequeue();
        inboundAap.Enqueue(aap);
        if (sink != null)
        {
            byte[] copy = (byte[])aap.Clone();
            notes.Enqueue(delegate { sink.AapFrame(copy); });
        }
    }

    // ---------------------------------------------------------------- ACL TX

    /// <summary>
    /// Called before a Windows ACL packet is written. Returns false only if the packet must wait:
    /// it is on the AirPods link while one of our fragmented PDUs is part-way out (send
    /// PopTxAcl's continuation fragments first, then call again). When true is returned the
    /// packet has been recorded (and, for SDP with SdpRewrite set, possibly rewritten in place,
    /// same length); if the write then fails, call AbortTx (a no-op for packets this class does
    /// not track).
    /// </summary>
    public bool BeginWindowsTx(byte[] acl)
    {
        Enter();
        try { TraceSig("win", acl); return BeginWindowsTxCore(acl); }
        catch (Exception ex) { LogException("BeginWindowsTx", ex); lastTx = LastTxKind.Untracked; return true; }
        finally { Leave(); }
    }

    bool BeginWindowsTxCore(byte[] acl)
    {
        if (acl == null || acl.Length < 4 || U16(acl, 2) != acl.Length - 4)
        {
            lastTx = LastTxKind.Untracked;
            return true;
        }
        int flags = U16(acl, 0);
        int handle = flags & 0x0FFF;
        if (aclHandle < 0 || handle != aclHandle)
        {
            int cnt;
            if (otherClassicInFlight.TryGetValue(handle, out cnt))
            {
                if (AtCapCore()) return false;      // every controller buffer is taken: wait for a completion
                otherClassicInFlight[handle] = cnt + 1;
                lastTx = LastTxKind.OtherClassic;
                lastTxHandle = handle;
                return true;
            }
            lastTx = LastTxKind.Untracked;
            return true;
        }

        // Never put a Windows fragment inside one of our fragmented PDUs on this link.
        if (NextIsContinuationCore()) return false;
        // Windows counts only its own packets against the controller's buffers (ours are hidden from it), so
        // without this it could send its full allowance while ours still occupy slots. Overfilling the Intel
        // AX210's ACL buffers wedges its bulk OUT endpoint until an HCI reset: no link drop frees it.
        if (AtCapCore()) return false;

        int dataLen = acl.Length - 4;
        int pb = (flags >> 12) & 3;
        if (pb == 1)
        {
            windowsFragmentRemaining = Math.Max(0, windowsFragmentRemaining - dataLen);
        }
        else if ((pb == 0 || pb == 2) && dataLen >= 2)
        {
            int l2len = U16(acl, 4);
            int total = 4 + l2len;
            windowsFragmentRemaining = Math.Max(0, total - dataLen);
            if (dataLen >= 4)
            {
                ushort cid = (ushort)U16(acl, 6);
                if (cid == SigCid && dataLen - 4 >= l2len)
                    ObserveWindowsSigPdu(acl, 8, l2len);
                else if (l2len > 0 && !safeMode && sdpChannels.ContainsValue(cid))
                {
                    bool whole = dataLen - 4 == l2len;
                    Log("[sdp win] PDU 0x" + (acl.Length > 8 ? acl[8].ToString("X2") : "??") + ", " + l2len + " bytes"
                        + (HasDid(acl, 8, Math.Min(acl.Length, 4 + dataLen)) ? ", Device ID record: " + HexHead(acl, 8, Math.Min(l2len, 48)) : "")
                        + (whole ? "" : " (split over ACL fragments: not rewritten)"));
                    if (whole) ApplySdpHook(acl, l2len);
                }
            }
        }
        else
        {
            windowsFragmentRemaining = 0;
        }
        inFlight.Add(Owner.Windows);
        lastTx = LastTxKind.Target;
        return true;
    }

    // ---- SDP hook (TX, Windows -> AirPods) ----
    // acl is a single-fragment L2CAP frame (start, complete) on the AirPods link whose CID is the
    // AirPods' end of an SDP channel. The SDP PDU (bytes 8..) is offered to SdpRewrite; a
    // same-length result is copied over it in place. No length ever changes, and fragmented SDP
    // frames never get here (they are left untouched rather than reassembled).
    static bool HasDid(byte[] b, int from, int to)
    {
        for (int i = from; i + 3 < to; i++)
        {
            if (b[i] == 0x19 && b[i + 1] == 0x12 && b[i + 2] == 0x00) return true;                        // UUID16 0x1200
            if (b[i] == 0x09 && b[i + 1] == 0x02 && b[i + 2] == 0x01 && b[i + 3] == 0x09) return true;     // VendorID attribute
        }
        return false;
    }
    static string HexHead(byte[] b, int o, int n)
    {
        var sb = new StringBuilder();
        for (int i = o; i < o + n && i < b.Length; i++) sb.Append(b[i].ToString("X2"));
        return sb.ToString();
    }

    void ApplySdpHook(byte[] acl, int l2len)
    {
        Func<byte[], byte[]> hook = SdpRewrite;
        if (hook == null) return;
        byte[] pdu = Slice(acl, 8, l2len);
        byte[] r;
        try { r = hook(pdu); }
        catch (Exception ex) { LogException("SdpRewrite", ex); return; }
        if (r == null) return;
        if (r.Length != l2len)
        {
            Log("SdpRewrite returned " + r.Length + " bytes for a " + l2len + "-byte PDU; ignored");
            return;
        }
        if (SameBytes(r, pdu)) return;
        Buffer.BlockCopy(r, 0, acl, 8, l2len);
        Log("SDP PDU 0x" + pdu[0].ToString("X2") + " to the AirPods rewritten (" + l2len + " bytes)");
    }

    /// <summary>Our next ACL packet for bulk OUT, or null (none, Windows mid-PDU, or at the credit cap).</summary>
    public byte[] PopTxAcl()
    {
        Enter();
        try
        {
            if (windowsFragmentRemaining != 0 || AtCapCore() || txQueue.Count == 0) return null;
            byte[] packet = txQueue.Dequeue();
            inFlight.Add(Owner.Aap);
            lastTx = LastTxKind.Target;
            return packet;
        }
        catch (Exception ex) { LogException("PopTxAcl", ex); return null; }
        finally { Leave(); }
    }

    /// <summary>The last write (BeginWindowsTx or PopTxAcl) failed: roll it back.</summary>
    public void AbortTx()
    {
        Enter();
        try
        {
            LastTxKind k = lastTx;
            lastTx = LastTxKind.None;
            // None: already aborted, or the link was reset (ledger cleared) since the write began.
            if (k == LastTxKind.Untracked || k == LastTxKind.None) return;
            if (k == LastTxKind.OtherClassic)
            {
                int cnt;
                if (otherClassicInFlight.TryGetValue(lastTxHandle, out cnt))
                    otherClassicInFlight[lastTxHandle] = Math.Max(0, cnt - 1);
                return;
            }
            // Target (the interrupt reader may already have completed or cleared it).
            if (inFlight.Count == 0) return;
            Owner o = inFlight[inFlight.Count - 1];
            inFlight.RemoveAt(inFlight.Count - 1);
            if (o == Owner.Windows)
            {
                windowsFragmentRemaining = 0;
            }
            else
            {
                // Never send orphan continuation fragments of a PDU whose start was lost.
                while (NextIsContinuationCore()) txQueue.Dequeue();
            }
        }
        catch (Exception ex) { LogException("AbortTx", ex); }
        finally { Leave(); }
    }

    // ---------------------------------------------------------------- reset

    /// <summary>USB reset / new USB-IP epoch: forget all link state.</summary>
    public void ResetLink()
    {
        Enter();
        try
        {
            ResetLinkCore();
            // Packets of other handles in flight at the end of an epoch will never be reported.
            List<int> keys = new List<int>(otherClassicInFlight.Keys);
            foreach (int k in keys) otherClassicInFlight[k] = 0;
        }
        catch (Exception ex) { LogException("ResetLink", ex); }
        finally { Leave(); }
    }

    void ResetLinkCore()
    {
        aclHandle = -1;
        encrypted = false;
        state = L2State.Idle;
        aapStage = AapStage.NotStarted;
        settingsBurstSeen = false;
        settingsReasked = false;
        inFlight.Clear();
        lastTx = LastTxKind.None;
        windowsFragmentRemaining = 0;
        pendingIncomingAcl = false;
        txQueue.Clear();
        inboundAap.Clear();
        rxReassembly.Clear();
        rxBufferingForUs = false;
        winOutstandingSigIds.Clear();
        sdpWinPendingScids.Clear();
        sdpRemotePendingScids.Clear();
        sdpChannels.Clear();
    }

    // ---------------------------------------------------------------- our signalling

    // Identifiers 0xE1..0xEF, skipping any Windows currently has outstanding on this link.
    byte AllocSigId()
    {
        int span = LastSigId - FirstSigId + 1;
        for (int tries = 0; tries < span; tries++)
        {
            byte id = nextSigId;
            nextSigId = nextSigId >= LastSigId ? FirstSigId : (byte)(nextSigId + 1);
            if (!winOutstandingSigIds.Contains(id)) return id;
        }
        byte f = nextSigId;
        nextSigId = nextSigId >= LastSigId ? FirstSigId : (byte)(nextSigId + 1);
        return f;
    }

    // L2CAP signalling on the AirPods' link (start fragments on CID 1): a few lines per connection, and the
    // only way to see why a link that came up is dropped again.
    void TraceSig(string dir, byte[] acl)
    {
        if (acl == null || acl.Length < 12 || aclHandle < 0) return;
        int hf = U16(acl, 0);
        int pbf = (hf >> 12) & 3;
        if ((hf & 0x0FFF) != aclHandle || (pbf != 0 && pbf != 2) || U16(acl, 6) != SigCid) return;   // host start fragments use PB 00
        int o = 8, end = Math.Min(acl.Length, 8 + U16(acl, 4));
        while (o + 4 <= end)
        {
            int code = acl[o], id = acl[o + 1], len = U16(acl, o + 2);
            var sb = new StringBuilder("[sig " + dir + "] ");
            string[] names = { "?", "CmdReject", "ConnReq", "ConnRsp", "ConfReq", "ConfRsp", "DiscReq", "DiscRsp", "EchoReq", "EchoRsp", "InfoReq", "InfoRsp" };
            sb.Append(code < names.Length ? names[code] : "0x" + code.ToString("X2")).Append(" id=").Append(id);
            int d = o + 4;
            if (code == 0x02 && len >= 4 && d + 4 <= end) sb.AppendFormat(" psm=0x{0:X4} scid=0x{1:X4}", U16(acl, d), U16(acl, d + 2));
            else if (code == 0x03 && len >= 8 && d + 8 <= end) sb.AppendFormat(" dcid=0x{0:X4} scid=0x{1:X4} result={2} status={3}", U16(acl, d), U16(acl, d + 2), U16(acl, d + 4), U16(acl, d + 6));
            else if ((code == 0x04 || code == 0x05) && d + 2 <= end) sb.AppendFormat(" cid=0x{0:X4}", U16(acl, d)).Append(code == 0x05 && d + 6 <= end ? " result=" + U16(acl, d + 4) : "");
            else if ((code == 0x06 || code == 0x07) && d + 4 <= end) sb.AppendFormat(" dcid=0x{0:X4} scid=0x{1:X4}", U16(acl, d), U16(acl, d + 2));
            else if (code == 0x01 && d + 2 <= end) sb.Append(" reason=" + U16(acl, d));
            else if ((code == 0x0A || code == 0x0B) && d + 2 <= end) sb.Append(" type=" + U16(acl, d));
            Log(sb.ToString());
            o += 4 + len;
        }
    }

    void InitiateL2capAap(int handle)
    {
        byte id = AllocSigId();
        byte[] sig = new byte[8];
        sig[0] = SigConnReq; sig[1] = id;
        Put16(sig, 2, 4);
        Put16(sig, 4, AapPsm);
        Put16(sig, 6, LocalAapCid);
        EnqueueL2capPdu(handle, SigCid, sig);
        state = L2State.ConnReqSent;
        stSigId = id;
        Log("AAP channel: Connection Request (PSM 0x1001) sent");
    }

    void EnqueueL2capPdu(int handle, ushort cid, byte[] payload)
    {
        byte[] pdu = new byte[4 + payload.Length];
        Put16(pdu, 0, payload.Length);
        Put16(pdu, 2, cid);
        Buffer.BlockCopy(payload, 0, pdu, 4, payload.Length);

        int frag = Math.Max(aclFragSize, 27);
        int offset = 0;
        bool first = true;
        while (offset < pdu.Length)
        {
            int end = Math.Min(offset + frag, pdu.Length);
            int n = end - offset;
            // PB=00 (first non-automatically-flushable) like BthPort.sys, so the A2DP automatic
            // flush timeout never flushes our packets; PB=01 for continuations.
            int hdr = (handle & 0x0FFF) | (first ? 0x0000 : 0x1000);
            byte[] acl = new byte[4 + n];
            Put16(acl, 0, hdr);
            Put16(acl, 2, n);
            Buffer.BlockCopy(pdu, offset, acl, 4, n);
            txQueue.Enqueue(acl);
            first = false;
            offset = end;
        }
    }

    // ---------------------------------------------------------------- observed signalling

    static bool IsSigRequest(byte code)
    {
        switch (code)
        {
            case 0x02: case 0x04: case 0x06: case 0x08: case 0x0A: case 0x0C: case 0x0E:
            case 0x10: case 0x12: case 0x14: case 0x17: case 0x19:
                return true;
            default:
                return false;
        }
    }

    static bool IsSigResponse(byte code)
    {
        switch (code)
        {
            case 0x01: case 0x03: case 0x05: case 0x07: case 0x09: case 0x0B: case 0x0D:
            case 0x0F: case 0x11: case 0x13: case 0x15: case 0x18: case 0x1A:
                return true;
            default:
                return false;
        }
    }

    void ObserveWindowsSigPdu(byte[] b, int off, int len)
    {
        int end = off + len;
        while (off + 4 <= end)
        {
            int n = U16(b, off + 2);
            if (off + 4 + n > end) break;
            ObserveWindowsSig(b[off], b[off + 1], b, off + 4, n);
            off += 4 + n;
        }
    }

    // A command Windows sends to the AirPods.
    void ObserveWindowsSig(byte code, byte id, byte[] b, int d, int n)
    {
        if (IsSigRequest(code)) winOutstandingSigIds.Add(id);
        switch (code)
        {
            case SigConnReq:
                if (n >= 4 && U16(b, d) == SdpPsm) sdpWinPendingScids.Add((ushort)U16(b, d + 2));
                break;
            case SigConnRsp:
                if (n >= 6)
                {
                    ushort dcid = (ushort)U16(b, d);       // Windows' CID
                    ushort scid = (ushort)U16(b, d + 2);   // AirPods' CID
                    int result = U16(b, d + 4);
                    if (sdpRemotePendingScids.Contains(scid))
                    {
                        if (result == 0 && dcid != 0) { sdpChannels[dcid] = scid; sdpRemotePendingScids.Remove(scid); }
                        else if (result != 1) sdpRemotePendingScids.Remove(scid);
                    }
                }
                break;
            case SigDisconnReq:
                if (n >= 4) sdpChannels.Remove((ushort)U16(b, d + 2));   // scid = Windows' CID
                break;
            case SigDisconnRsp:
                if (n >= 4) sdpChannels.Remove((ushort)U16(b, d));       // dcid = Windows' CID
                break;
        }
    }

    // A command the AirPods send to Windows (not one of ours).
    void ObserveRemoteSig(byte code, byte id, byte[] b, int d, int n)
    {
        if (IsSigResponse(code))
        {
            bool pending = code == SigConnRsp && n >= 6 && U16(b, d + 4) == 0x0001;
            if (!pending) winOutstandingSigIds.Remove(id);
        }
        switch (code)
        {
            case SigConnReq:
                if (n >= 4 && U16(b, d) == SdpPsm) sdpRemotePendingScids.Add((ushort)U16(b, d + 2));
                break;
            case SigConnRsp:
                if (n >= 6)
                {
                    ushort dcid = (ushort)U16(b, d);       // AirPods' CID
                    ushort scid = (ushort)U16(b, d + 2);   // Windows' CID
                    int result = U16(b, d + 4);
                    if (sdpWinPendingScids.Contains(scid))
                    {
                        if (result == 0 && dcid != 0) { sdpChannels[scid] = dcid; sdpWinPendingScids.Remove(scid); }
                        else if (result != 1) sdpWinPendingScids.Remove(scid);
                    }
                }
                break;
            case SigDisconnReq:
                if (n >= 4) sdpChannels.Remove((ushort)U16(b, d));       // dcid = Windows' CID
                break;
            case SigDisconnRsp:
                if (n >= 4) sdpChannels.Remove((ushort)U16(b, d + 2));   // scid = Windows' CID
                break;
        }
    }

    // ---------------------------------------------------------------- helpers

    bool AddrMatches(byte[] b, int off)
    {
        for (int i = 0; i < 6; i++) if (b[off + i] != targetBdAddr[i]) return false;
        return true;
    }

    static int U16(byte[] b, int off) { return b[off] | (b[off + 1] << 8); }

    static void Put16(byte[] b, int off, int v) { b[off] = (byte)v; b[off + 1] = (byte)(v >> 8); }

    static int BitCount(int v) { int c = 0; while (v != 0) { c += v & 1; v >>= 1; } return c; }

    static byte[] Slice(byte[] b, int off, int len)
    {
        byte[] r = new byte[len];
        Buffer.BlockCopy(b, off, r, 0, len);
        return r;
    }

    static void AddRange(List<byte> l, byte[] b, int off, int len)
    {
        for (int i = 0; i < len; i++) l.Add(b[off + i]);
    }

    static bool StartsWith(byte[] b, byte[] prefix)
    {
        if (b.Length < prefix.Length) return false;
        for (int i = 0; i < prefix.Length; i++) if (b[i] != prefix[i]) return false;
        return true;
    }

    static bool SameBytes(byte[] a, byte[] b)
    {
        if (a == null || b == null) return a == b;
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
        return true;
    }

    // An L2CAP PDU as received from the controller (PB=10, first automatically flushable).
    static byte[] BuildAclL2capRx(int handle, ushort cid, byte[] body, int off, int len)
    {
        byte[] acl = new byte[8 + len];
        Put16(acl, 0, (handle & 0x0FFF) | 0x2000);
        Put16(acl, 2, 4 + len);
        Put16(acl, 4, len);
        Put16(acl, 6, cid);
        Buffer.BlockCopy(body, off, acl, 8, len);
        return acl;
    }

    // =====================================================================================
    // Self-test: the Rust unit tests' scenarios plus the additions, fed synthetic HCI packets.
    // =====================================================================================

    sealed class FakeSink : IHciSink
    {
        public readonly List<byte[]> Frames = new List<byte[]>();
        public readonly List<string> Logs = new List<string>();
        public int Incoming, Status, Ble;
        public void AapFrame(byte[] aap) { Frames.Add(aap); }
        public void BleProximity(int rssi, ulong address, byte[] appleMfgData) { Ble++; }
        public void IncomingAcl() { Incoming++; }
        public readonly List<ulong> Pods = new List<ulong>();
        public void PodChanged(ulong address) { Pods.Add(address); }
        public void StatusChanged() { Status++; }
        public void Log(string line) { Logs.Add(line); }
    }

    sealed class SelfTestFailure : Exception
    {
        public SelfTestFailure(string m) : base(m) { }
    }

    static void Check(bool cond, string what)
    {
        if (!cond) throw new SelfTestFailure(what);
    }

    static string Hex(byte[] b)
    {
        if (b == null) return "null";
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < b.Length; i++) { if (i > 0) sb.Append(' '); sb.Append(b[i].ToString("X2")); }
        return sb.ToString();
    }

    static byte[] B(params int[] v)
    {
        byte[] r = new byte[v.Length];
        for (int i = 0; i < v.Length; i++) r[i] = (byte)v[i];
        return r;
    }

    static byte[] Cat(params byte[][] parts)
    {
        List<byte> l = new List<byte>();
        foreach (byte[] p in parts) l.AddRange(p);
        return l.ToArray();
    }

    static byte[] MakeAclRx(int handle, int cid, byte[] body)
    {
        return BuildAclL2capRx(handle, (ushort)cid, body, 0, body.Length);
    }

    // Host -> controller frame as Windows sends it (PB=00).
    static byte[] MakeAclTx(int handle, int cid, byte[] body)
    {
        byte[] a = MakeAclRx(handle, cid, body);
        a[1] = (byte)(a[1] & 0x0F);
        return a;
    }

    static byte[] Rep(int value, int count)
    {
        byte[] r = new byte[count];
        for (int i = 0; i < count; i++) r[i] = (byte)value;
        return r;
    }

    static void CheckFwd(MitmEventAction a, byte[] expected, string what)
    {
        Check(a.Kind == MitmEventKind.Forward && SameBytes(a.Data, expected),
            what + ": expected Forward(" + Hex(expected) + "), got " + a.Kind + "(" + Hex(a.Data) + ")");
    }

    static void CheckConsume(MitmEventAction a, string what)
    {
        Check(a.Kind == MitmEventKind.Consume, what + ": expected Consume, got " + a.Kind + "(" + Hex(a.Data) + ")");
    }

    static void CheckRx(MitmAclRxAction a, MitmAclRxKind kind, string what)
    {
        Check(a.Kind == kind, what + ": expected " + kind + ", got " + a.Kind + "(" + Hex(a.Data) + ")");
    }

    static L2capMitm Connected(FakeSink s)
    {
        L2capMitm m = new L2capMitm(0, s);
        m.aclHandle = 1;
        m.state = L2State.Open;
        m.stRemoteCid = 0x0509;
        return m;
    }

    const ulong TestAddr = 0xAABBCCDDEEFFUL;
    static readonly byte[] TestAddrLe = { 0xFF, 0xEE, 0xDD, 0xCC, 0xBB, 0xAA };

    static byte[] ConnComplete(int handle, byte[] addrLe, int enc)
    {
        return Cat(B(EvtConnComplete, 11, 0x00, handle & 0xFF, handle >> 8), addrLe, B(0x01, enc));
    }

    public static string SelfTest()
    {
        string current = "";
        try
        {
            current = "pages_to_other_devices_fail_fast_only_while_airpods_busy_or_after_a_timeout"; T_PageThrottle();
            current = "follows_whichever_pair_connects_and_the_one_picked"; T_SeveralPairs();
            current = "a_controllers_first_connection_is_never_throttled"; T_ProtectHid();
            current = "leaving_safe_mode_reopens_aap_only_on_a_live_encrypted_link"; T_LeavingSafeMode();
            current = "credits_follow_wire_order_even_if_aap_was_queued_first"; T_CreditsWireOrder();
            current = "completed_packets_preserve_interleaved_other_handles_and_windows_counts"; T_CompletedPacketsInterleaved();
            current = "aborted_aap_does_not_consume_windows_credit_or_send_an_orphan_fragment"; T_AbortedAap();
            current = "fragmentation_keeps_aap_and_windows_separate_in_both_directions"; T_FragmentationBothDirections();
            current = "disconnect_and_controller_reset_discard_stale_traffic_before_handle_reuse"; T_DisconnectAndResetStale();
            current = "full_airpods_l2cap_handshake_aap_and_credit_reconciliation"; T_FullHandshake();
            current = "settings_reasked_fires_once_on_first_in_ear_before_burst_and_resets_on_disconnect"; T_SettingsReasked();
            current = "compound_and_fragmented_l2cap_signaling_handles_multi_aap_and_mixed_windows_commands"; T_CompoundFragmented();
            current = "classic_7_buffer_cap_tracks_multi_handle_and_resets_cleanly_on_disconnect_and_hci_reset"; T_Classic7Cap();
            current = "tracks_incoming_acl_request_and_disconnect_reason_exclusively_for_target_airpods"; T_IncomingAclAndReason();
            current = "rewrites_aggressive_ble_scan_params"; T_RewriteScan();
            current = "bd_addr_is_matched_little_endian"; T_BdAddr();
            current = "windows_tx_waits_while_our_pdu_is_part_way_out"; T_MustWait();
            current = "abort_after_untracked_write_is_a_noop"; T_AbortUntracked();
            current = "signalling_ids_avoid_windows_outstanding_and_ambiguous_reject_goes_to_windows"; T_SigIdCollision();
            current = "command_reject_for_our_request_closes_attempt"; T_RejectOurs();
            current = "encryption_change_v2_opens_channel"; T_EncV2();
            current = "sdp_channels_tracked"; T_SdpTracking();
            current = "sdp_hook_rewrites_windows_sdp_response"; T_SdpHook();
            current = "sink_notifications"; T_SinkNotifications();
            current = "safe_mode_is_pass_through_and_disconnects_cleanly"; T_SafeModePassThrough();
            current = "peer_disconnect_and_late_disconnect_response"; T_PeerDisconnect();
            current = "public_reset_link_zeroes_other_handle_credits"; T_PublicReset();
            current = "queue_payload_errors_and_large_payload_fragmentation"; T_QueueErrors();
            current = "fuzz_never_throws"; T_Fuzz();
        }
        catch (SelfTestFailure f) { return current + ": " + f.Message; }
        catch (Exception ex) { return current + ": unexpected " + ex.GetType().Name + ": " + ex.Message + "\n" + ex.StackTrace; }
        return "OK";
    }

    static void T_PageThrottle()
    {
        L2capMitm m = new L2capMitm(0, new FakeSink());
        // Create_Connection: opcode 0x0405, plen 13, addr, packet type, PSRM, reserved, clock offset, ARS
        Func<byte, byte[]> page = a => B(0x05, 0x04, 13, a, 2, 3, 4, 5, 6, 0x18, 0xCC, 1, 0, 0, 0, 1);
        byte[] other = page(9);
        Check(!m.RewriteHciCommand(other) && other[11] == 1, "idle: a page to another device goes through");
        // ConnComplete page timeout (0x04) for that device
        m.OnHciEvent(B(3, 11, 0x04, 0xFF, 0x0F, 9, 2, 3, 4, 5, 6, 1, 0));
        other = page(9);
        Check(m.RewriteHciCommand(other) && other[11] == 0xFF && other[15] == 0xFF, "after a timeout: fails at once");
        byte[] third = page(7);
        Check(!m.RewriteHciCommand(third), "a different device is still paged");
        // AirPods (target 0) connected: every other page fails fast, AirPods pages are untouched
        m.OnHciEvent(B(3, 11, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0));
        third = page(7);
        Check(m.RewriteHciCommand(third), "AirPods connected: other page fails at once");
        byte[] mine = page(0); mine[4] = 0; mine[5] = 0; mine[6] = 0; mine[7] = 0; mine[8] = 0;
        Check(!m.RewriteHciCommand(mine), "AirPods page untouched");
    }

    static void T_SeveralPairs()
    {
        const ulong A = 0x0A0000000001UL, C = 0x0C0000000003UL, Other = 0x0D0000000004UL;
        Func<ulong, byte[]> le = a => { var r = new byte[6]; for (int i = 0; i < 6; i++) r[i] = (byte)(a >> (8 * i)); return r; };
        Func<ulong, byte[]> page = a => Cat(B(0x05, 0x04, 13), le(a), B(0x18, 0xCC, 1, 0, 0, 0, 1));
        var s = new FakeSink(); var m = new L2capMitm(A, s);
        m.SetPods(new[] { A, C }); m.SetPods(new ulong[0]);
        m.OnHciEvent(ConnComplete(7, le(Other), 0));
        Check(m.Target == A && s.Pods.Count == 0 && m.AclHandle < 0, "someone's keyboard connecting changes nothing");
        m.OnHciEvent(ConnComplete(2, le(C), 1));
        Check(m.Target == C && m.AclHandle == 2 && s.Pods.Count == 1 && s.Pods[0] == C, "the other pair connects: it's followed");
        Check(m.PopTxAcl() != null, "and its AAP channel is opened");
        m.OnHciEvent(ConnComplete(1, le(A), 1));
        Check(m.Target == C && m.AclHandle == 2 && s.Pods.Count == 1, "a second pair doesn't take over a live link");
        Check(m.Prefer(A) && m.Target == C, "picking another pair waits for the live link to end");
        Check(!m.RewriteHciCommand(page(A)), "but Windows may already page the pair that was picked");
        Check(m.RewriteHciCommand(page(Other)), "and nothing else");
        m.OnHciEvent(B(5, 4, 0, 2, 0, 0x13));
        Check(m.Target == A && m.AclHandle < 0 && s.Pods.Count == 2 && s.Pods[1] == A, "link ended: the picked pair is followed");
        m.OnHciEvent(ConnComplete(3, le(A), 1));
        Check(m.Target == A && m.AclHandle == 3, "and it's used when it connects");
        Check(!m.Prefer(Other) && m.Target == A, "only AirPods can be picked");
        m.OnHciEvent(B(5, 4, 0, 3, 0, 0x13));
        Check(m.Prefer(C) && m.Target == C && m.AclHandle < 0, "nothing linked: picking works at once");
    }

    static void T_ProtectHid()
    {
        const ulong Pad = 0x0E0000000005UL;
        byte[] padLe = { 5, 0, 0, 0, 0, 0x0E };
        Func<byte[]> page = () => Cat(B(0x05, 0x04, 13), padLe, B(0x18, 0xCC, 1, 0, 0, 0, 1));
        var m = new L2capMitm(0, new FakeSink());
        m.ProtectAtStart(new[] { Pad });
        m.OnHciEvent(B(0x0E, 4, 1, 0x03, 0x0C, 0));                          // HCI_Reset: a new session
        m.OnHciEvent(B(3, 11, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0));              // AirPods linked
        Check(!m.RewriteHciCommand(page()), "just started: the controller is really paged, even with the AirPods linked");
        m.protectUntil = DateTime.UtcNow.AddSeconds(-1);
        Check(m.RewriteHciCommand(page()), "later it's throttled like everything else");
        m.Pairing(90); Check(!m.RewriteHciCommand(page()), "pairing a new device: it's really paged");
        m.Pairing(0); Check(m.RewriteHciCommand(page()), "pairing over: throttled again");
    }

    static void T_LeavingSafeMode()
    {
        L2capMitm m = new L2capMitm(0, new FakeSink());
        m.SetSafeMode(true);
        m.OnHciEvent(B(3, 11, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 0));
        m.SetSafeMode(false);
        Check(m.PopTxAcl() == null, "nothing sent on an unencrypted link");
        m.SetSafeMode(true);
        m.OnHciEvent(B(8, 4, 0, 1, 0, 1));
        Check(m.PopTxAcl() == null, "nothing sent in safe mode");
        m.SetSafeMode(false);
        m.SetSafeMode(false);
        Check(m.PopTxAcl() != null, "ConnReq sent after leaving safe mode");
        Check(m.PopTxAcl() == null, "only one ConnReq");
        m.SetSafeMode(true);
        m.ResetLink();
        m.SetSafeMode(false);
        Check(m.PopTxAcl() == null, "nothing after reset");
    }

    static void T_CreditsWireOrder()
    {
        L2capMitm m = Connected(new FakeSink());
        byte[] one = B(0x13, 5, 1, 1, 0, 1, 0);
        Check(m.QueueAapPayload(B(1)) == null, "queue");
        byte[] windows = MakeAclRx(1, SigCid, new byte[8]);
        Check(m.BeginWindowsTx(windows), "w1");
        Check(m.BeginWindowsTx(windows), "w2");
        Check(m.PopTxAcl() != null, "aap");
        Check(m.BeginWindowsTx(windows), "w3");
        CheckFwd(m.OnHciEvent(one), one, "ncp1");
        CheckFwd(m.OnHciEvent(one), one, "ncp2");
        CheckConsume(m.OnHciEvent(one), "ncp3");
        CheckFwd(m.OnHciEvent(one), one, "ncp4");
        Check(m.inFlight.Count == 0, "in_flight empty");
    }

    static void T_CompletedPacketsInterleaved()
    {
        L2capMitm m = Connected(new FakeSink());
        Check(m.QueueAapPayload(B(1)) == null, "queue");
        Check(m.PopTxAcl() != null, "pop");
        // Rust returned false (untracked); the C# contract returns true (= go ahead), untracked.
        Check(m.BeginWindowsTx(MakeAclRx(0x99, 0x40, B(1, 2))), "untracked handle proceeds");
        Check(m.inFlight.Count == 1 && m.otherClassicInFlight.Count == 0, "untracked handle not recorded");
        Check(m.BeginWindowsTx(MakeAclRx(1, 0x42, B(1, 2))), "target");
        byte[] mixed = B(0x13, 13, 3, 0x99, 0, 5, 0, 1, 0, 2, 0, 0x23, 1, 4, 0);
        byte[] kept = B(0x13, 13, 3, 0x99, 0, 5, 0, 1, 0, 1, 0, 0x23, 1, 4, 0);
        CheckFwd(m.OnHciEvent(mixed), kept, "mixed1");
        Check(m.QueueAapPayload(B(2)) == null, "queue2");
        Check(m.PopTxAcl() != null, "pop2");
        mixed = B(0x13, 9, 2, 1, 0, 1, 0, 0x99, 0, 5, 0);
        kept = B(0x13, 5, 1, 0x99, 0, 5, 0);
        CheckFwd(m.OnHciEvent(mixed), kept, "mixed2");
        Check(m.inFlight.Count == 0, "in_flight empty");
    }

    static void T_AbortedAap()
    {
        L2capMitm m = Connected(new FakeSink());
        byte[] one = B(0x13, 5, 1, 1, 0, 1, 0);
        Check(m.BeginWindowsTx(MakeAclRx(1, 0x42, B(1, 2))), "w");
        Check(m.QueueAapPayload(new byte[1024]) == null, "queue");
        Check(m.PopTxAcl() != null, "pop first fragment");
        Check(m.NextIsContinuation(), "continuation next");
        m.AbortTx();
        Check(m.PopTxAcl() == null, "orphan continuation dropped");
        CheckFwd(m.OnHciEvent(one), one, "windows credit kept");
        Check(m.inFlight.Count == 0, "in_flight empty");
    }

    static void T_FragmentationBothDirections()
    {
        L2capMitm m = Connected(new FakeSink());
        byte[] partial = MakeAclRx(1, 0x42, B(1, 2));
        partial[4] = 4;
        Check(m.QueueAapPayload(B(1)) == null, "queue");
        Check(m.BeginWindowsTx(partial), "partial");
        Check(m.PopTxAcl() == null, "AAP waits for Windows continuation");
        Check(!m.HasPendingAapTx(), "not pending while Windows mid-PDU");
        Check(m.BeginWindowsTx(B(1, 0x10, 2, 0, 3, 4)), "continuation");
        Check(m.PopTxAcl() != null, "AAP after Windows PDU done");

        byte[] truncated = MakeAclRx(1, LocalAapCid, B(1, 2));
        truncated[4] = 4;
        CheckRx(m.OnAclRx(truncated), MitmAclRxKind.Consume, "truncated AAP start");
        CheckRx(m.OnAclRx(partial), MitmAclRxKind.Forward, "Windows start");
        CheckRx(m.OnAclRx(B(1, 0x10, 2, 0, 3, 4)), MitmAclRxKind.Forward, "Windows continuation");
        Check(m.PopInboundAap() == null, "no AAP frame");
    }

    static void T_DisconnectAndResetStale()
    {
        byte[][] events = { B(0x05, 4, 0, 1, 0, 0x13), B(0x0e, 4, 1, 3, 0x0c, 0) };
        foreach (byte[] ev in events)
        {
            L2capMitm m = Connected(new FakeSink());
            Check(m.QueueAapPayload(B(1)) == null, "q1");
            Check(m.QueueAapPayload(B(2)) == null, "q2");
            Check(m.PopTxAcl() != null, "pop");
            m.OnHciEvent(ev);
            Check(m.AclHandle == -1, "handle cleared");
            Check(m.inFlight.Count == 0, "in_flight cleared");
            Check(m.PopTxAcl() == null, "queue cleared");
            m.OnHciEvent(B(3, 11, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1, 1));
            byte[] p = m.PopTxAcl();
            Check(p != null && p[8] == SigConnReq, "ConnReq after reconnect");
            Check(m.PopTxAcl() == null, "only ConnReq");
        }
    }

    static byte[] AapPayloadOf(byte[] acl, int expectedCid, string what)
    {
        Check(acl != null && acl.Length >= 8, what + ": packet");
        Check(U16(acl, 2) == acl.Length - 4 && U16(acl, 4) == acl.Length - 8, what + ": lengths");
        Check(U16(acl, 6) == expectedCid, what + ": cid 0x" + U16(acl, 6).ToString("X4"));
        return Slice(acl, 8, acl.Length - 8);
    }

    static void T_FullHandshake()
    {
        FakeSink s = new FakeSink();
        L2capMitm m = new L2capMitm(TestAddr, s);

        byte[] conn = ConnComplete(0x42, TestAddrLe, 0);
        Check(m.OnHciEvent(conn).Kind == MitmEventKind.Forward, "conn fwd");
        Check(m.AclHandle == 0x42, "handle 0x42");
        Check(m.PopTxAcl() == null, "nothing before encryption");

        Check(m.OnHciEvent(B(EvtEncryptionChange, 4, 0, 0x42, 0, 1)).Kind == MitmEventKind.Forward, "enc fwd");
        byte[] connReq = m.PopTxAcl();
        Check(connReq != null && connReq[8] == SigConnReq, "ConnReq");
        Check(U16(connReq, 0) == 0x0042, "ConnReq PB=00 on handle 0x42");
        Check(U16(connReq, 6) == SigCid && U16(connReq, 10) == 4 && U16(connReq, 12) == AapPsm && U16(connReq, 14) == LocalAapCid, "ConnReq PSM/SCID");
        byte sigId = connReq[9];
        Check(sigId >= FirstSigId && sigId <= LastSigId, "sig id range");

        byte[] connRsp = B(SigConnRsp, sigId, 8, 0, 0x55, 0x00, LocalAapCid & 0xFF, LocalAapCid >> 8, 0, 0, 0, 0);
        CheckRx(m.OnAclRx(MakeAclRx(0x42, SigCid, connRsp)), MitmAclRxKind.Consume, "ConnRsp consumed");
        byte[] cfgReq = m.PopTxAcl();
        Check(cfgReq != null && cfgReq[8] == SigConfReq, "ConfReq");
        Check(SameBytes(Slice(cfgReq, 10, 10), B(8, 0, 0x55, 0, 0, 0, 1, 2, 0x00, 0x04)), "ConfReq dcid/MTU 1024: " + Hex(cfgReq));
        byte cfgId = cfgReq[9];

        byte[] peerCfgReq = B(SigConfReq, 0x07, 4, 0, LocalAapCid & 0xFF, LocalAapCid >> 8, 0, 0);
        CheckRx(m.OnAclRx(MakeAclRx(0x42, SigCid, peerCfgReq)), MitmAclRxKind.Consume, "peer ConfReq consumed");
        byte[] cfgRsp = m.PopTxAcl();
        Check(cfgRsp != null && SameBytes(Slice(cfgRsp, 8, 10), B(SigConfRsp, 0x07, 6, 0, 0x55, 0, 0, 0, 0, 0)), "our ConfRsp: " + Hex(cfgRsp));

        byte[] peerCfgRsp = B(SigConfRsp, cfgId, 6, 0, LocalAapCid & 0xFF, LocalAapCid >> 8, 0, 0, 0, 0);
        CheckRx(m.OnAclRx(MakeAclRx(0x42, SigCid, peerCfgRsp)), MitmAclRxKind.Consume, "peer ConfRsp consumed");
        Check(m.IsAapOpen, "open");

        byte[] hs = m.PopTxAcl();
        Check(SameBytes(AapPayloadOf(hs, 0x55, "handshake"), AapHandshake), "handshake bytes");
        Check(m.PopTxAcl() == null, "only handshake first");

        byte[] hsAck = B(0x01, 0x00, 0x04, 0x00, 0x00, 0x00, 0x01, 0x00, 0x03, 0x00);
        CheckRx(m.OnAclRx(MakeAclRx(0x42, LocalAapCid, hsAck)), MitmAclRxKind.Consume, "hs ack consumed");
        Check(SameBytes(m.PopInboundAap(), hsAck), "hs ack delivered");
        Check(SameBytes(AapPayloadOf(m.PopTxAcl(), 0x55, "features"), AapEnableFeatures), "features bytes");
        Check(m.PopTxAcl() == null, "only features");

        byte[] featAck = B(0x04, 0x00, 0x04, 0x00, 0x2B, 0x00, 0x01, 0x00);
        CheckRx(m.OnAclRx(MakeAclRx(0x42, LocalAapCid, featAck)), MitmAclRxKind.Consume, "features ack consumed");
        m.PopInboundAap();
        Check(SameBytes(AapPayloadOf(m.PopTxAcl(), 0x55, "subscribe"), AapSubscribeNotifications), "subscribe bytes");
        Check(SameBytes(AapPayloadOf(m.PopTxAcl(), 0x55, "claim"), AapClaimConnection), "claim bytes");

        CheckConsume(m.OnHciEvent(B(EvtNumCompletedPackets, 5, 1, 0x42, 0x00, 7, 0x00)), "7 of ours consumed");

        CheckRx(m.OnAclRx(MakeAclRx(0x0099, 0x0041, B(0xDE, 0xAD, 0xBE, 0xEF))), MitmAclRxKind.Forward, "other handle untouched");

        byte[] ear = B(0x04, 0x00, 0x04, 0x00, 0x06, 0x00, 0x00, 0x02);
        CheckRx(m.OnAclRx(MakeAclRx(0x42, LocalAapCid, ear)), MitmAclRxKind.Consume, "ear consumed");
        Check(SameBytes(m.PopInboundAap(), ear), "ear frame delivered");
        Check(s.Frames.Count == 3 && SameBytes(s.Frames[2], ear), "sink got 3 frames");
        // The in-ear frame arrived before any 0x09/0x1D burst, so the one-time re-ask fired too.
        Check(SameBytes(AapPayloadOf(m.PopTxAcl(), 0x55, "re-subscribe"), AapSubscribeNotifications), "re-subscribe bytes");
        Check(SameBytes(AapPayloadOf(m.PopTxAcl(), 0x55, "re-claim"), AapClaimConnection), "re-claim bytes");
        Check(m.PacketsRx == 3 && m.PacketsTx == 6, "counters rx=" + m.PacketsRx + " tx=" + m.PacketsTx);
    }

    static void T_SettingsReasked()
    {
        L2capMitm m = new L2capMitm(0, new FakeSink());
        m.aclHandle = 1; m.state = L2State.Open; m.stRemoteCid = 0x0055; m.aapStage = AapStage.Subscribed;

        byte[] bothInCase = B(0x04, 0x00, 0x04, 0x00, 0x06, 0x00, 0x02, 0x02);
        CheckRx(m.OnAclRx(MakeAclRx(1, LocalAapCid, bothInCase)), MitmAclRxKind.Consume, "in case");
        Check(m.PopTxAcl() == null, "no re-ask while in case");

        byte[] oneInEar = B(0x04, 0x00, 0x04, 0x00, 0x06, 0x00, 0x00, 0x02);
        CheckRx(m.OnAclRx(MakeAclRx(1, LocalAapCid, oneInEar)), MitmAclRxKind.Consume, "in ear");
        Check(m.PopTxAcl() != null, "re-subscribe");
        Check(m.PopTxAcl() != null, "re-claim");
        Check(m.PopTxAcl() == null, "only two");

        m.OnAclRx(MakeAclRx(1, LocalAapCid, oneInEar));
        Check(m.PopTxAcl() == null, "only once");

        m.ResetLink();
        m.aclHandle = 1; m.state = L2State.Open; m.stRemoteCid = 0x0055; m.aapStage = AapStage.Subscribed;
        m.OnAclRx(MakeAclRx(1, LocalAapCid, B(0x04, 0x00, 0x04, 0x00, 0x09, 0x00, 0x0D, 0x02, 0, 0, 0)));
        m.OnAclRx(MakeAclRx(1, LocalAapCid, oneInEar));
        Check(m.PopTxAcl() == null, "burst seen blocks re-ask");
    }

    static void T_CompoundFragmented()
    {
        L2capMitm m = new L2capMitm(TestAddr, new FakeSink());
        m.OnHciEvent(ConnComplete(1, TestAddrLe, 1));
        byte[] connReq = m.PopTxAcl();
        Check(connReq != null, "ConnReq sent");
        byte sigId = connReq[9];

        byte[] compound = Cat(
            B(SigConnRsp, sigId, 8, 0, 0x55, 0x00, LocalAapCid & 0xFF, LocalAapCid >> 8, 0, 0, 0, 0),
            B(SigConfReq, 0x09, 4, 0, LocalAapCid & 0xFF, LocalAapCid >> 8, 0, 0));
        byte[] full = MakeAclRx(1, SigCid, compound);
        int split = 12;
        byte[] frag1 = Cat(B(0x01, 0x20, split - 4, 0), Slice(full, 4, split - 4));
        byte[] frag2 = Cat(B(0x01, 0x10, full.Length - split, 0), Slice(full, split, full.Length - split));
        CheckRx(m.OnAclRx(frag1), MitmAclRxKind.Consume, "frag1");
        CheckRx(m.OnAclRx(frag2), MitmAclRxKind.Consume, "frag2");

        byte[] cfgReq = m.PopTxAcl();
        Check(cfgReq != null && cfgReq[8] == SigConfReq, "our ConfReq");
        byte cfgId = cfgReq[9];
        byte[] cfgRsp = m.PopTxAcl();
        Check(cfgRsp != null && cfgRsp[8] == SigConfRsp && cfgRsp[9] == 0x09, "our ConfRsp");

        byte[] winCmd = B(SigConfReq, 0x33, 4, 0, 0x40, 0x00, 0x00, 0x00);
        byte[] aapCfgRsp = B(SigConfRsp, cfgId, 6, 0, LocalAapCid & 0xFF, LocalAapCid >> 8, 0, 0, 0, 0);
        MitmAclRxAction a = m.OnAclRx(MakeAclRx(1, SigCid, Cat(winCmd, aapCfgRsp)));
        CheckRx(a, MitmAclRxKind.ForwardRebuilt, "mixed");
        Check(SameBytes(a.Data, MakeAclRx(1, SigCid, winCmd)), "rebuilt = Windows cmd only: " + Hex(a.Data));
        Check(m.IsAapOpen, "open");
        Check(m.PopTxAcl() != null, "handshake queued");

        // A fragmented signalling PDU that is entirely Windows' is forwarded reassembled.
        byte[] winOnly = MakeAclRx(1, SigCid, Cat(winCmd, B(SigConnRsp, 0x34, 8, 0, 0x41, 0, 0x42, 0, 0, 0, 0, 0)));
        byte[] w1 = Cat(B(0x01, 0x20, 8, 0), Slice(winOnly, 4, 8));
        byte[] w2 = Cat(B(0x01, 0x10, winOnly.Length - 12, 0), Slice(winOnly, 12, winOnly.Length - 12));
        CheckRx(m.OnAclRx(w1), MitmAclRxKind.Consume, "win frag1 held");
        a = m.OnAclRx(w2);
        CheckRx(a, MitmAclRxKind.ForwardRebuilt, "win frag2");
        Check(SameBytes(a.Data, winOnly), "reassembled Windows PDU");
    }

    static void T_Classic7Cap()
    {
        L2capMitm m = new L2capMitm(TestAddr, new FakeSink());
        m.OnHciEvent(B(EvtCommandComplete, 11, 0x01, 0x05, 0x10, 0x00, 0x00, 0x04, 0xF0, 0x07, 0x00, 0x08, 0x00));
        Check(m.classicMaxBuffers == 7 && m.aclFragSize == 1020, "buffer size parsed");
        m.OnHciEvent(ConnComplete(1, TestAddrLe, 0));
        m.OnHciEvent(ConnComplete(5, B(0x11, 0x22, 0x33, 0x44, 0x55, 0x66), 0));
        m.state = L2State.Open; m.stRemoteCid = 0x0055;

        for (int i = 0; i < 4; i++) Check(m.BeginWindowsTx(MakeAclRx(5, 0x40, B(1, 2, 3))), "other " + i);
        for (int i = 0; i < 3; i++) Check(m.BeginWindowsTx(MakeAclRx(1, 0x41, B(4, 5, 6))), "target " + i);
        Check(m.AtClassicCreditCap(), "at cap");

        Check(m.QueueAapPayload(Rep(0xAA, 600)) == null, "queue 600");
        Check(m.HasPendingAapTx(), "pending");
        Check(m.PopTxAcl() == null, "waits at cap");

        byte[] ncpOther = B(EvtNumCompletedPackets, 5, 1, 0x05, 0x00, 1, 0x00);
        CheckFwd(m.OnHciEvent(ncpOther), ncpOther, "other completion forwarded");
        Check(!m.AtClassicCreditCap(), "below cap");
        Check(m.PopTxAcl() != null, "AAP takes slot");
        Check(!m.NextIsContinuation(), "single fragment");

        m.OnHciEvent(B(EvtDisconnComplete, 4, 0x00, 0x05, 0x00, 0x13));
        Check(m.TotalClassicInFlight() == 4, "other handle pruned: " + m.TotalClassicInFlight());
        // at the cap Windows waits too, on any tracked handle; a completion lets it go again
        m.OnHciEvent(ConnComplete(6, B(0x21, 0x22, 0x33, 0x44, 0x55, 0x66), 0));
        for (int i = 0; i < 3; i++) Check(m.BeginWindowsTx(MakeAclRx(1, 0x41, B(7))), "fill " + i);
        Check(m.AtClassicCreditCap(), "full again");
        Check(!m.BeginWindowsTx(MakeAclRx(1, 0x41, B(8))), "Windows waits on the target link at the cap");
        Check(!m.BeginWindowsTx(MakeAclRx(6, 0x40, B(8))), "Windows waits on another link at the cap");
        Check(m.BeginWindowsTx(MakeAclRx(0x0EF, 0x40, B(8))), "untracked (LE) handle not held");
        m.OnHciEvent(B(EvtNumCompletedPackets, 5, 1, 0x01, 0x00, 1, 0x00));
        Check(m.BeginWindowsTx(MakeAclRx(1, 0x41, B(8))), "goes after a completion");
        m.ClearCreditLedger();
        Check(m.TotalClassicInFlight() == 0, "valve clears the ledger");

        m.OnHciCommand(B(0x42, 0x20, 0x06, 0x01, 0, 0, 0, 0, 0));
        Check(m.LeScanEnabled == 1, "scan on");
        m.OnHciEvent(B(EvtCommandComplete, 4, 1, 0x03, 0x0C, 0x00));
        Check(m.TotalClassicInFlight() == 0, "reset clears");
        Check(m.LeScanEnabled == 0, "scan off after reset");
    }

    static void T_IncomingAclAndReason()
    {
        FakeSink s = new FakeSink();
        L2capMitm m = new L2capMitm(TestAddr, s);
        m.OnHciEvent(B(EvtConnRequest, 10, 0, 1, 2, 3, 4, 5, 0x18, 0x04, 0x24, 0x01));
        Check(!m.TakeIncomingAclRequest(), "other address");
        m.OnHciEvent(B(EvtConnRequest, 10, 0xFF, 0xEE, 0xDD, 0xCC, 0xBB, 0xAA, 0x18, 0x04, 0x24, 0x02));
        Check(!m.TakeIncomingAclRequest(), "SCO link");
        m.OnHciEvent(B(EvtConnRequest, 10, 0xFF, 0xEE, 0xDD, 0xCC, 0xBB, 0xAA, 0x18, 0x04, 0x24, 0x01));
        Check(m.TakeIncomingAclRequest(), "AirPods ACL");
        Check(!m.TakeIncomingAclRequest(), "once");
        Check(s.Incoming == 1, "sink.IncomingAcl once");

        m.OnHciEvent(ConnComplete(2, TestAddrLe, 0));
        Check(m.LastDisconnectReason == -1, "no reason yet");
        m.OnHciEvent(B(EvtDisconnComplete, 4, 0x00, 0x02, 0x00, 0x13));
        Check(m.LastDisconnectReason == 0x13, "reason 0x13");
    }

    static void T_RewriteScan()
    {
        L2capMitm m = new L2capMitm(TestAddr, new FakeSink());
        byte[] ext = B(0x41, 0x20, 0x08, 0x00, 0x00, 0x01, 0x01, 0x12, 0x00, 0x12, 0x00);
        Check(m.RewriteHciCommand(ext), "ext rewritten");
        Check(SameBytes(ext, B(0x41, 0x20, 0x08, 0x00, 0x00, 0x01, 0x01, 0x60, 0x00, 0x18, 0x00)), "ext idle: " + Hex(ext));
        byte[] gentle = B(0x41, 0x20, 0x08, 0x00, 0x00, 0x01, 0x00, 0xA0, 0x00, 0x14, 0x00);
        Check(!m.RewriteHciCommand(gentle), "gentle untouched");

        m.OnHciEvent(ConnComplete(5, TestAddrLe, 1));
        byte[] flush = B(0x28, 0x0C, 0x04, 0x05, 0x00, 0x99, 0x00);
        Check(!m.RewriteHciCommand(flush), "flush timeout untouched");
        Check(SameBytes(flush, B(0x28, 0x0C, 0x04, 0x05, 0x00, 0x99, 0x00)), "flush bytes");

        byte[] extConn = B(0x41, 0x20, 0x08, 0x00, 0x00, 0x01, 0x01, 0x12, 0x00, 0x12, 0x00);
        Check(m.RewriteHciCommand(extConn), "ext conn");
        Check(SameBytes(extConn, B(0x41, 0x20, 0x08, 0x00, 0x00, 0x01, 0x00, 0xA0, 0x00, 0x14, 0x00)), "ext connected: " + Hex(extConn));
        byte[] leg = B(0x0B, 0x20, 0x07, 0x01, 0x12, 0x00, 0x12, 0x00, 0x00, 0x00);
        Check(m.RewriteHciCommand(leg), "legacy");
        Check(SameBytes(leg, B(0x0B, 0x20, 0x07, 0x00, 0xA0, 0x00, 0x14, 0x00, 0x00, 0x00)), "legacy connected: " + Hex(leg));

        m.SetSafeMode(true);
        byte[] extSafe = B(0x41, 0x20, 0x08, 0x00, 0x00, 0x01, 0x01, 0x12, 0x00, 0x12, 0x00);
        Check(!m.RewriteHciCommand(extSafe), "safe mode: no rewrite");
    }

    static void T_BdAddr()
    {
        L2capMitm m = new L2capMitm(0xA1B2C3D4E5F6UL, new FakeSink());
        m.OnHciEvent(ConnComplete(0x0B, B(0xF6, 0xE5, 0xD4, 0xC3, 0xB2, 0xA1), 0));
        Check(m.AclHandle == 0x0B, "LE address matched");
        L2capMitm m2 = new L2capMitm(0xA1B2C3D4E5F6UL, new FakeSink());
        m2.OnHciEvent(ConnComplete(0x0B, B(0xA1, 0xB2, 0xC3, 0xD4, 0xE5, 0xF6), 0));
        Check(m2.AclHandle == -1, "big-endian bytes must not match");
    }

    static void T_MustWait()
    {
        L2capMitm m = Connected(new FakeSink());
        m.otherClassicInFlight[7] = 0;
        Check(m.QueueAapPayload(new byte[1500]) == null, "queue");
        byte[] f1 = m.PopTxAcl();
        Check(f1 != null && (f1[1] & 0x30) == 0x00, "first fragment PB=00");
        Check(m.NextIsContinuation(), "continuation pending");
        byte[] w = MakeAclRx(1, 0x42, B(1, 2));
        Check(!m.BeginWindowsTx(w), "Windows on AirPods link must wait");
        Check(m.inFlight.Count == 1, "waiting packet not recorded");
        Check(m.BeginWindowsTx(MakeAclRx(7, 0x42, B(1, 2))), "other link proceeds");
        byte[] f2 = m.PopTxAcl();
        Check(f2 != null && (f2[1] & 0x30) == 0x10, "continuation PB=01");
        Check(U16(f1, 2) + U16(f2, 2) == 1504, "fragments carry the whole PDU");
        Check(m.BeginWindowsTx(w), "Windows proceeds after our PDU");
        Check(m.inFlight.Count == 3, "in flight A A W");
    }

    static void T_AbortUntracked()
    {
        L2capMitm m = Connected(new FakeSink());
        Check(m.BeginWindowsTx(MakeAclRx(1, 0x42, B(1, 2))), "w");
        Check(m.BeginWindowsTx(MakeAclRx(0x80, 0x04, B(1, 2))), "LE/untracked");
        m.AbortTx();
        Check(m.inFlight.Count == 1, "Windows entry kept");
        Check(m.otherClassicInFlight.Count == 0, "nothing tracked for unknown handle");
        m.AbortTx();
        Check(m.inFlight.Count == 1, "second abort does not pop a completed write");
    }

    static void T_SigIdCollision()
    {
        FakeSink s = new FakeSink();
        L2capMitm m = new L2capMitm(TestAddr, s);
        m.OnHciEvent(ConnComplete(1, TestAddrLe, 0));
        // Windows sends an Information Request with identifier 0xE1 on the AirPods link.
        Check(m.BeginWindowsTx(MakeAclTx(1, SigCid, B(0x0A, 0xE1, 2, 0, 2, 0))), "info req");
        m.OnHciEvent(B(EvtEncryptionChange, 4, 0, 1, 0, 1));
        byte[] connReq = m.PopTxAcl();
        Check(connReq != null && connReq[9] == 0xE2, "our id skips 0xE1: " + Hex(connReq));
        // Windows then (by coincidence) uses 0xE2 too.
        Check(m.BeginWindowsTx(MakeAclTx(1, SigCid, B(0x0A, 0xE2, 2, 0, 3, 0))), "info req 2");
        // A Command Reject with identifier 0xE2 is ambiguous: it must reach Windows.
        byte[] rej = MakeAclRx(1, SigCid, B(SigCmdReject, 0xE2, 2, 0, 0, 0));
        CheckRx(m.OnAclRx(rej), MitmAclRxKind.Forward, "ambiguous reject forwarded");
        Check(m.state == L2State.ConnReqSent, "still waiting for our response");
        // The Information Response for 0xE1 is Windows' and is forwarded; it frees 0xE1.
        CheckRx(m.OnAclRx(MakeAclRx(1, SigCid, B(0x0B, 0xE1, 4, 0, 2, 0, 1, 0))), MitmAclRxKind.Forward, "info rsp forwarded");
        Check(!m.winOutstandingSigIds.Contains(0xE1), "0xE1 released");
        Check(!m.winOutstandingSigIds.Contains(0xE2), "0xE2 released by the reject");
        // Our Connection Response is still recognised by CID and consumed.
        byte[] connRsp = B(SigConnRsp, 0xE2, 8, 0, 0x55, 0x00, LocalAapCid & 0xFF, LocalAapCid >> 8, 0, 0, 0, 0);
        CheckRx(m.OnAclRx(MakeAclRx(1, SigCid, connRsp)), MitmAclRxKind.Consume, "our ConnRsp consumed");
        Check(m.state == L2State.Configuring, "configuring");
    }

    static void T_RejectOurs()
    {
        L2capMitm m = new L2capMitm(TestAddr, new FakeSink());
        m.OnHciEvent(ConnComplete(1, TestAddrLe, 1));
        byte[] connReq = m.PopTxAcl();
        byte id = connReq[9];
        byte[] winCmd = B(0x0B, 0x10, 4, 0, 2, 0, 1, 0);
        MitmAclRxAction a = m.OnAclRx(MakeAclRx(1, SigCid, Cat(B(SigCmdReject, id, 2, 0, 0, 0), winCmd)));
        CheckRx(a, MitmAclRxKind.ForwardRebuilt, "reject stripped");
        Check(SameBytes(a.Data, MakeAclRx(1, SigCid, winCmd)), "Windows part kept");
        Check(m.state == L2State.Idle, "attempt closed");
        // Reject mentioning our CID (invalid CID) is ours whatever its identifier.
        m.state = L2State.Open; m.stRemoteCid = 0x55;
        CheckRx(m.OnAclRx(MakeAclRx(1, SigCid, B(SigCmdReject, 0x05, 6, 0, 2, 0, 0x01, 0x7F, 0x55, 0))), MitmAclRxKind.Consume, "invalid-CID reject ours");
        Check(m.state == L2State.Idle, "closed");
    }

    static void T_EncV2()
    {
        L2capMitm m = new L2capMitm(TestAddr, new FakeSink());
        m.OnHciEvent(ConnComplete(3, TestAddrLe, 0));
        Check(m.PopTxAcl() == null, "none yet");
        CheckFwd(m.OnHciEvent(B(EvtEncryptionChangeV2, 5, 0, 3, 0, 1, 16)), B(EvtEncryptionChangeV2, 5, 0, 3, 0, 1, 16), "v2 fwd");
        byte[] p = m.PopTxAcl();
        Check(p != null && p[8] == SigConnReq, "ConnReq after v2");
        // A second encryption change (key refresh style) must not restart the attempt.
        m.OnHciEvent(B(EvtEncryptionChange, 4, 0, 3, 0, 1));
        Check(m.PopTxAcl() == null, "no second ConnReq");
    }

    static void T_SdpTracking()
    {
        L2capMitm m = new L2capMitm(TestAddr, new FakeSink());
        m.OnHciEvent(ConnComplete(1, TestAddrLe, 0));
        // Windows-initiated SDP: ConnReq PSM 1, SCID 0x0040.
        Check(m.BeginWindowsTx(MakeAclTx(1, SigCid, B(SigConnReq, 0x05, 4, 0, 0x01, 0x00, 0x40, 0x00))), "win ConnReq");
        Check(m.sdpChannels.Count == 0, "not yet open");
        CheckRx(m.OnAclRx(MakeAclRx(1, SigCid, B(SigConnRsp, 0x05, 8, 0, 0x50, 0x00, 0x40, 0x00, 1, 0, 0, 0))), MitmAclRxKind.Forward, "pending rsp");
        Check(m.sdpChannels.Count == 0, "pending is not open");
        CheckRx(m.OnAclRx(MakeAclRx(1, SigCid, B(SigConnRsp, 0x05, 8, 0, 0x50, 0x00, 0x40, 0x00, 0, 0, 0, 0))), MitmAclRxKind.Forward, "success rsp");
        Check(m.sdpChannels.Count == 1 && m.sdpChannels[0x40] == 0x50, "SDP channel 0x40<->0x50");

        // AirPods-initiated SDP: ConnReq PSM 1, SCID 0x0060; Windows answers DCID 0x0041.
        CheckRx(m.OnAclRx(MakeAclRx(1, SigCid, B(SigConnReq, 0x02, 4, 0, 0x01, 0x00, 0x60, 0x00))), MitmAclRxKind.Forward, "remote ConnReq");
        Check(m.BeginWindowsTx(MakeAclTx(1, SigCid, B(SigConnRsp, 0x02, 8, 0, 0x41, 0x00, 0x60, 0x00, 0, 0, 0, 0))), "win ConnRsp");
        Check(m.sdpChannels.Count == 2 && m.sdpChannels[0x41] == 0x60, "SDP channel 0x41<->0x60");

        // A non-SDP connection is not tracked.
        Check(m.BeginWindowsTx(MakeAclTx(1, SigCid, B(SigConnReq, 0x06, 4, 0, 0x19, 0x00, 0x42, 0x00))), "AVDTP ConnReq");
        m.OnAclRx(MakeAclRx(1, SigCid, B(SigConnRsp, 0x06, 8, 0, 0x51, 0x00, 0x42, 0x00, 0, 0, 0, 0)));
        Check(m.sdpChannels.Count == 2 && !m.sdpChannels.ContainsKey(0x42), "AVDTP not SDP");

        // The AirPods close 0x41; Windows closes 0x40.
        m.OnAclRx(MakeAclRx(1, SigCid, B(SigDisconnReq, 0x03, 4, 0, 0x41, 0x00, 0x60, 0x00)));
        Check(!m.sdpChannels.ContainsKey(0x41), "0x41 closed");
        Check(m.BeginWindowsTx(MakeAclTx(1, SigCid, B(SigDisconnReq, 0x07, 4, 0, 0x50, 0x00, 0x40, 0x00))), "win DisconnReq");
        Check(m.sdpChannels.Count == 0, "all closed");

        // Link loss forgets SDP channels.
        Check(m.BeginWindowsTx(MakeAclTx(1, SigCid, B(SigConnReq, 0x08, 4, 0, 0x01, 0x00, 0x43, 0x00))), "win ConnReq 2");
        m.OnAclRx(MakeAclRx(1, SigCid, B(SigConnRsp, 0x08, 8, 0, 0x52, 0x00, 0x43, 0x00, 0, 0, 0, 0)));
        Check(m.sdpChannels.Count == 1, "open again");
        m.OnHciEvent(B(EvtDisconnComplete, 4, 0, 1, 0, 0x13));
        Check(m.sdpChannels.Count == 0, "cleared on disconnect");
    }

    static void T_SdpHook()
    {
        FakeSink s = new FakeSink();
        L2capMitm m = new L2capMitm(TestAddr, s);
        m.OnHciEvent(ConnComplete(1, TestAddrLe, 1));
        m.PopTxAcl(); // our AAP ConnReq
        // The AirPods open SDP to Windows: AirPods' CID 0x0060, Windows' CID 0x0041.
        CheckRx(m.OnAclRx(MakeAclRx(1, SigCid, B(SigConnReq, 0x02, 4, 0, 0x01, 0x00, 0x60, 0x00))), MitmAclRxKind.Forward, "remote SDP ConnReq");
        Check(m.BeginWindowsTx(MakeAclTx(1, SigCid, B(SigConnRsp, 0x02, 8, 0, 0x41, 0x00, 0x60, 0x00, 0, 0, 0, 0))), "win ConnRsp");

        int calls = 0;
        byte[] seen = null;
        m.SdpRewrite = delegate(byte[] pdu)
        {
            calls++;
            seen = (byte[])pdu.Clone();
            byte[] r = (byte[])pdu.Clone();
            r[r.Length - 1] = 0x99;
            return r;
        };

        // Windows' SDP_ServiceSearchAttributeResponse (0x07) to the AirPods, single fragment.
        byte[] sdpRsp = B(0x07, 0x00, 0x01, 0x00, 0x05, 0x00, 0x02, 0x35, 0x00, 0x00);
        byte[] tx = MakeAclTx(1, 0x60, sdpRsp);
        Check(m.BeginWindowsTx(tx), "SDP response proceeds");
        Check(calls == 1 && SameBytes(seen, sdpRsp), "hook called with the SDP PDU from its id byte: " + Hex(seen));
        Check(SameBytes(tx, MakeAclTx(1, 0x60, B(0x07, 0x00, 0x01, 0x00, 0x05, 0x00, 0x02, 0x35, 0x00, 0x99))), "payload substituted in place: " + Hex(tx));

        // Fragmented SDP frame: skipped, untouched.
        byte[] frag = MakeAclTx(1, 0x60, sdpRsp);
        frag[4] = (byte)(sdpRsp.Length + 10);
        m.windowsFragmentRemaining = 0;
        byte[] fragCopy = (byte[])frag.Clone();
        Check(m.BeginWindowsTx(frag), "fragment proceeds");
        Check(calls == 1 && SameBytes(frag, fragCopy), "fragmented frame not offered/changed");
        Check(m.BeginWindowsTx(Cat(B(0x01, 0x10, 10, 0), Rep(0, 10))), "continuation proceeds");
        Check(calls == 1, "continuation not offered");

        // Other CIDs (Windows' own CID, AVDTP) and other handles are never offered.
        m.otherClassicInFlight[2] = 0;
        m.ClearCreditLedger();     // not about credits: no completions are simulated in this test
        Check(m.BeginWindowsTx(MakeAclTx(1, 0x41, sdpRsp)) && m.BeginWindowsTx(MakeAclTx(2, 0x60, sdpRsp)) && m.BeginWindowsTx(MakeAclTx(1, 0x45, sdpRsp)), "others proceed");
        Check(calls == 1, "only the AirPods-side SDP CID on the AirPods link");

        // Length-changing output is ignored; null is no change; exceptions are contained.
        m.SdpRewrite = delegate(byte[] pdu) { calls++; return new byte[pdu.Length + 1]; };
        byte[] tx2 = MakeAclTx(1, 0x60, sdpRsp);
        Check(m.BeginWindowsTx(tx2) && calls == 2 && SameBytes(tx2, MakeAclTx(1, 0x60, sdpRsp)), "other length ignored");
        m.SdpRewrite = delegate(byte[] pdu) { calls++; return null; };
        byte[] tx3 = MakeAclTx(1, 0x60, sdpRsp);
        Check(m.BeginWindowsTx(tx3) && calls == 3 && SameBytes(tx3, MakeAclTx(1, 0x60, sdpRsp)), "null = unchanged");
        m.SdpRewrite = delegate(byte[] pdu) { calls++; throw new InvalidOperationException("boom"); };
        byte[] tx4 = MakeAclTx(1, 0x60, sdpRsp);
        Check(m.BeginWindowsTx(tx4) && calls == 4 && SameBytes(tx4, MakeAclTx(1, 0x60, sdpRsp)), "throwing hook = unchanged");

        // RX (AirPods -> Windows) SDP is never rewritten.
        m.SdpRewrite = delegate(byte[] pdu) { calls++; return new byte[pdu.Length]; };
        CheckRx(m.OnAclRx(MakeAclRx(1, 0x41, B(0x06, 0x00, 0x01, 0x00, 0x00))), MitmAclRxKind.Forward, "RX untouched");
        Check(calls == 4, "RX not offered");

        // Safe mode: no rewriting.
        m.SetSafeMode(true);
        byte[] tx5 = MakeAclTx(1, 0x60, sdpRsp);
        Check(m.BeginWindowsTx(tx5) && calls == 4 && SameBytes(tx5, MakeAclTx(1, 0x60, sdpRsp)), "safe mode: not offered");
        Check(m.inFlight.Count > 0, "credits still tracked in safe mode");
    }

    static void T_SinkNotifications()
    {
        FakeSink s = new FakeSink();
        L2capMitm m = new L2capMitm(TestAddr, s);
        m.OnHciEvent(ConnComplete(4, TestAddrLe, 1));
        Check(s.Status == 1, "status on handle change: " + s.Status);
        byte id = m.PopTxAcl()[9];
        m.OnAclRx(MakeAclRx(4, SigCid, B(SigConnRsp, id, 8, 0, 0x55, 0x00, LocalAapCid & 0xFF, LocalAapCid >> 8, 0, 0, 0, 0)));
        byte cfgId = m.PopTxAcl()[9];
        m.OnAclRx(MakeAclRx(4, SigCid, B(SigConfReq, 0x07, 4, 0, LocalAapCid & 0xFF, LocalAapCid >> 8, 0, 0)));
        int before = s.Status;
        m.OnAclRx(MakeAclRx(4, SigCid, B(SigConfRsp, cfgId, 6, 0, LocalAapCid & 0xFF, LocalAapCid >> 8, 0, 0, 0, 0)));
        Check(m.IsAapOpen && s.Status == before + 1, "status on open");
        m.OnAclRx(MakeAclRx(4, LocalAapCid, B(0x04, 0x00, 0x04, 0x00, 0x06, 0x00, 0x01, 0x01)));
        Check(s.Frames.Count == 1, "AapFrame");
        before = s.Status;
        m.SetSafeMode(true);
        Check(s.Status == before + 1, "status on safe mode (open->closed and safe in one notification)");
        m.OnHciEvent(B(EvtDisconnComplete, 4, 0, 4, 0, 0x08));
        Check(s.Status == before + 2, "status on disconnect");
        foreach (string l in s.Logs) Check(l.IndexOf("EXCEPTION", StringComparison.Ordinal) < 0, "logged: " + l);

        // A sink that re-enters the MITM from a callback must not deadlock or corrupt state.
        ReentrantSink rs = new ReentrantSink();
        L2capMitm r = new L2capMitm(TestAddr, rs);
        rs.M = r;
        r.OnHciEvent(ConnComplete(4, TestAddrLe, 1));
        Check(rs.SeenHandle == 4, "re-entrant read saw the new handle");
    }

    sealed class ReentrantSink : IHciSink
    {
        public L2capMitm M;
        public int SeenHandle = -1;
        public void AapFrame(byte[] aap) { }
        public void BleProximity(int rssi, ulong address, byte[] appleMfgData) { }
        public void IncomingAcl() { }
        public void PodChanged(ulong address) { }
        public void StatusChanged() { SeenHandle = M.AclHandle; M.QueueAapPayload(B(1)); }
        public void Log(string line) { }
    }

    static void T_SafeModePassThrough()
    {
        L2capMitm m = Connected(new FakeSink());
        m.SetSafeMode(true);
        Check(!m.IsAapOpen, "closed");
        byte[] disc = m.PopTxAcl();
        Check(disc != null && SameBytes(Slice(disc, 8, 8), B(SigDisconnReq, disc[9], 4, 0, 0x09, 0x05, 0x01, 0x7F)), "DisconnReq: " + Hex(disc));
        CheckRx(m.OnAclRx(MakeAclRx(1, LocalAapCid, B(4, 0, 4, 0, 6, 0, 0, 0))), MitmAclRxKind.Forward, "safe mode forwards");
        Check(m.QueueAapPayload(B(1)) != null, "queue refused in safe mode");
        byte[] ext = B(0x41, 0x20, 0x08, 0x00, 0x00, 0x01, 0x01, 0x12, 0x00, 0x12, 0x00);
        Check(!m.RewriteHciCommand(ext), "no rewrite");
    }

    static void T_PeerDisconnect()
    {
        L2capMitm m = Connected(new FakeSink());
        CheckRx(m.OnAclRx(MakeAclRx(1, SigCid, B(SigDisconnReq, 0x21, 4, 0, 0x01, 0x7F, 0x09, 0x05))), MitmAclRxKind.Consume, "peer DisconnReq ours");
        byte[] rsp = m.PopTxAcl();
        Check(rsp != null && SameBytes(Slice(rsp, 8, 8), B(SigDisconnRsp, 0x21, 4, 0, 0x01, 0x7F, 0x09, 0x05)), "DisconnRsp: " + Hex(rsp));
        Check(!m.IsAapOpen, "closed");
        // A late Disconnection Response for our CID is swallowed and changes nothing.
        m.state = L2State.ConnReqSent; m.stSigId = 0xE5;
        CheckRx(m.OnAclRx(MakeAclRx(1, SigCid, B(SigDisconnRsp, 0xE4, 4, 0, 0x09, 0x05, 0x01, 0x7F))), MitmAclRxKind.Consume, "late DisconnRsp");
        Check(m.state == L2State.ConnReqSent, "new attempt untouched");
        // Windows' own Disconnection Response is forwarded.
        CheckRx(m.OnAclRx(MakeAclRx(1, SigCid, B(SigDisconnRsp, 0x04, 4, 0, 0x50, 0x00, 0x40, 0x00))), MitmAclRxKind.Forward, "Windows DisconnRsp");
    }

    static void T_PublicReset()
    {
        L2capMitm m = new L2capMitm(TestAddr, new FakeSink());
        m.OnHciEvent(ConnComplete(5, B(1, 2, 3, 4, 5, 6), 0));
        int sent = 0;
        for (int i = 0; i < 9; i++) if (m.BeginWindowsTx(MakeAclRx(5, 0x40, B(1)))) sent++;
        Check(m.AtClassicCreditCap(), "cap");
        Check(sent == m.classicMaxBuffers, "Windows held at the cap: sent " + sent);
        m.ResetLink();
        Check(m.TotalClassicInFlight() == 0 && !m.AtClassicCreditCap(), "reset frees stale credits");
        Check(m.BeginWindowsTx(MakeAclRx(5, 0x40, B(1))) && m.TotalClassicInFlight() == 1, "handle still tracked");
    }

    static void T_QueueErrors()
    {
        L2capMitm m = new L2capMitm(TestAddr, new FakeSink());
        Check(m.QueueAapPayload(B(1)) != null, "not open");
        m.aclHandle = 1; m.state = L2State.Open; m.stRemoteCid = 0x55;
        Check(m.QueueAapPayload(null) != null, "null");
        Check(m.QueueAapPayload(new byte[0x10000]) != null, "too long");
        m.aclFragSize = 27;
        Check(m.QueueAapPayload(Rep(7, 100)) == null, "100 bytes");
        int total = 0, count = 0;
        byte[] p;
        while ((p = m.PopTxAcl()) != null)
        {
            Check(U16(p, 2) <= 27, "fragment fits");
            Check(((p[1] & 0x30) == 0x10) == (count > 0), "PB flags");
            total += U16(p, 2); count++;
        }
        Check(total == 104 && count == 4, "fragments " + count + " total " + total);
    }

    static void T_Fuzz()
    {
        FakeSink s = new FakeSink();
        L2capMitm m = new L2capMitm(TestAddr, s);
        Random rnd = new Random(12345);
        int[] evCodes = { 3, 4, 5, 8, 0x0E, 0x13, 0x59 };
        for (int iter = 0; iter < 50000; iter++)
        {
            if (iter % 997 == 0) { m.OnHciEvent(ConnComplete(1, TestAddrLe, 1)); continue; }
            if (iter % 1999 == 0) { m.SetSafeMode(!m.IsSafeMode); continue; }
            if (iter % 7 == 0) m.SdpRewrite = (iter % 2 == 0) ? (Func<byte[], byte[]>)delegate(byte[] x) { return (byte[])x.Clone(); } : null;
            int kind = rnd.Next(6);
            byte[] b = new byte[rnd.Next(0, 40)];
            rnd.NextBytes(b);
            if (b.Length >= 2 && kind < 3) { b[0] = (byte)(rnd.Next(3)); b[1] = (byte)(b[1] & 0x30); }
            if (b.Length >= 4 && rnd.Next(2) == 0) Put16(b, 2, b.Length - 4);
            if (b.Length >= 8 && rnd.Next(2) == 0) Put16(b, 6, rnd.Next(3) == 0 ? LocalAapCid : SigCid);
            if (b.Length >= 8 && rnd.Next(3) == 0) Put16(b, 4, b.Length - 8);
            switch (kind)
            {
                case 0: m.OnAclRx(b); break;
                case 1: m.BeginWindowsTx(b); break;
                case 2: m.OnAclRx(b); m.PopTxAcl(); break;
                case 3:
                    if (b.Length >= 2) b[0] = (byte)evCodes[rnd.Next(evCodes.Length)];
                    if (b.Length >= 2 && rnd.Next(2) == 0) b[1] = (byte)(b.Length - 2);
                    MitmEventAction a = m.OnHciEvent(b);
                    Check(a.Kind == MitmEventKind.Consume || a.Data != null, "forward data non-null");
                    break;
                case 4: m.OnHciCommand(b); m.RewriteHciCommand(b); break;
                default: m.AbortTx(); m.PopInboundAap(); m.QueueAapPayload(b); break;
            }
            Check(m.TotalClassicInFlight() >= 0, "in-flight non-negative");
        }
        m.OnHciEvent(null); m.OnAclRx(null); m.BeginWindowsTx(null); m.OnHciCommand(null); m.RewriteHciCommand(null);
        foreach (string l in s.Logs) Check(l.IndexOf("EXCEPTION", StringComparison.Ordinal) < 0, "logged: " + l);
    }
}
