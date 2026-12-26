// PodPCProxy: shared contract between the three parts of the HCI proxy service.
//
//   UsbIpServer (USB side)  <->  IHciMitm (Bluetooth side, L2capMitm)  ->  IHciSink (service / pipe)
//
// Design and protocol logic ported from Gumko/airpods-native-win (MIT), crates/airpods-hci-service.
// C# 5 only (built with the .NET Framework 4 csc that ships with Windows): no string interpolation,
// no ?. operator, no nameof, no expression-bodied members, no out var, no tuples syntax.
//
// Threading: the USB side calls every IHciMitm method while holding lock(mitm). IHciMitm
// implementations must never block and never call back into the USB side.
using System;
using System.Collections.Generic;

public enum MitmEventKind { Forward, Consume }

// Result of IHciMitm.OnHciEvent: forward Data (possibly credit-adjusted) to Windows, or drop it.
public struct MitmEventAction
{
    public MitmEventKind Kind;
    public byte[] Data;          // the event to forward (Kind == Forward); never null when forwarding
    public static MitmEventAction Forward(byte[] d) { MitmEventAction a; a.Kind = MitmEventKind.Forward; a.Data = d; return a; }
    public static MitmEventAction Consume() { MitmEventAction a; a.Kind = MitmEventKind.Consume; a.Data = null; return a; }
}

public enum MitmAclRxKind { Forward, ForwardRebuilt, Consume }

// Result of IHciMitm.OnAclRx: forward untouched, forward a rebuilt packet, or drop it.
public struct MitmAclRxAction
{
    public MitmAclRxKind Kind;
    public byte[] Data;          // only for ForwardRebuilt
    public static MitmAclRxAction Forward() { MitmAclRxAction a; a.Kind = MitmAclRxKind.Forward; a.Data = null; return a; }
    public static MitmAclRxAction Rebuilt(byte[] d) { MitmAclRxAction a; a.Kind = MitmAclRxKind.ForwardRebuilt; a.Data = d; return a; }
    public static MitmAclRxAction Consume() { MitmAclRxAction a; a.Kind = MitmAclRxKind.Consume; a.Data = null; return a; }
}

// The Bluetooth side. Buffers are exact-length arrays (no separate length argument).
// HCI commands = USB control transfers (bmRequestType 0x20) from Windows to the controller.
// HCI events   = interrupt IN from the controller.
// ACL          = bulk OUT (Windows -> controller) and bulk IN (controller -> Windows).
public interface IHciMitm
{
    // Windows -> controller: an HCI command. Observe (e.g. LE scan state, HCI_Reset).
    void OnHciCommand(byte[] cmd);
    // May rewrite the command in place before it is sent; returns true if it changed it.
    bool RewriteHciCommand(byte[] cmd);

    // Controller -> Windows: an HCI event. Number_Of_Completed_Packets credits for our own
    // injected ACL packets must be removed so Windows' flow control stays exact.
    MitmEventAction OnHciEvent(byte[] evt);
    // Controller -> Windows: an ACL packet (4-byte HCI ACL header included).
    MitmAclRxAction OnAclRx(byte[] acl);

    // Windows -> controller ACL. Called before a Windows ACL packet is written; returns false
    // if it must wait (e.g. the AirPods link is mid-way through one of our fragmented PDUs).
    bool BeginWindowsTx(byte[] acl);
    // Our own ACL packets waiting to be written to bulk OUT (null when none).
    byte[] PopTxAcl();
    bool NextIsContinuation();
    bool HasPendingAapTx();
    bool AtClassicCreditCap();
    int TotalClassicInFlight();
    void ClearCreditLedger();                    // safety valve: forget the in-flight count
    void AbortTx();

    // USB reset / new USB-IP epoch: forget all link state.
    void ResetLink();

    // Service side.
    byte[] PopInboundAap();                     // next complete AAP payload received (null when none)
    string QueueAapPayload(byte[] aap);         // null on success, else an error message
    void DisconnectAapCleanly();
    bool TakeIncomingAclRequest();              // true once after HCI_Connection_Request from the AirPods
    void SetSafeMode(bool enabled);             // safe mode: close our channel, pass everything through
    // Several pairs: AAP is spoken to one at a time, the one that's connected.
    ulong Target { get; }
    void SetPods(IEnumerable<ulong> all);       // every AirPods pair Windows knows
    bool Prefer(ulong address);                 // the pair the user picked; false = not one of them
    void Pairing(int seconds);                  // a new device is being paired: let Windows page anything meanwhile
    void ProtectAtStart(IEnumerable<ulong> hid);// controllers/keyboards Windows forgets if its first page to them fails
    bool IsSafeMode { get; }
    bool IsAapOpen { get; }
    int AclHandle { get; }                      // -1 when the AirPods are not connected
    int LeScanEnabled { get; }                  // -1 unknown, 0 off, 1 on
    int LastDisconnectReason { get; }           // -1 unknown
    long PacketsRx { get; }
    long PacketsTx { get; }
}

// Where the proxy reports things (implemented by the service; the pipe server forwards them).
public interface IHciSink
{
    void AapFrame(byte[] aap);                          // one AAP payload from the AirPods
    void BleProximity(int rssi, ulong address, byte[] appleMfgData);   // Apple 0x004C proximity record seen in LE adverts; address as WinRT's BluetoothAddress
    void IncomingAcl();                                 // the AirPods are connecting (before BLE shows it)
    void PodChanged(ulong address);                     // from here on everything is about this pair
    void StatusChanged();                               // IHciMitm state changed (open/closed, handle, safe mode)
    void Log(string line);
}

// Wakes the bulk OUT worker as soon as there is something of ours to send.
public sealed class TxWaker
{
    readonly object gate = new object();
    bool pending;
    public void Notify() { lock (gate) { pending = true; System.Threading.Monitor.PulseAll(gate); } }
    // Waits up to timeoutMs for a Notify; returns true if one happened.
    public bool Wait(int timeoutMs)
    {
        lock (gate)
        {
            if (!pending) System.Threading.Monitor.Wait(gate, timeoutMs);
            bool p = pending; pending = false; return p;
        }
    }
}
