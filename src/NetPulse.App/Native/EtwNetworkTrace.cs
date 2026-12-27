using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using NetPulse.Core;

namespace NetPulse.App.Native;

/// <summary>
/// Real-time ETW session on Microsoft-Windows-Kernel-Network. The kernel reports each TCP and UDP
/// send and receive with the owning PID and byte count. Packet contents are never captured.
/// Requires administrator rights. Offsets below are for 64-bit Windows.
/// </summary>
public sealed class EtwNetworkTrace : IDisposable
{
    const string SessionName = "NetPulse-Network";
    static readonly Guid Provider = new("7DD42A49-5329-4832-8DFD-43D979153A88");
    const int PropertiesSize = 120, BufferBytes = PropertiesSize + 2048, LogfileSize = 448;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate void EventRecordCallback(IntPtr record);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int StartTraceW(out ulong handle, string name, IntPtr properties);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    static extern int ControlTraceW(ulong handle, string? name, IntPtr properties, int code);
    [DllImport("advapi32.dll")]
    static extern int EnableTraceEx2(ulong handle, ref Guid provider, int control, byte level,
        ulong matchAny, ulong matchAll, int timeout, IntPtr parameters);
    [DllImport("advapi32.dll", SetLastError = true)]
    static extern ulong OpenTraceW(IntPtr logfile);
    [DllImport("advapi32.dll")]
    static extern int ProcessTrace(ulong[] handles, int count, IntPtr start, IntPtr end);
    [DllImport("advapi32.dll")]
    static extern int CloseTrace(ulong handle);

    readonly Action<NetworkEvent> _onEvent;
    readonly EventRecordCallback _callback; // held so the delegate is not collected
    ulong _session, _consumer = ulong.MaxValue;
    IntPtr _logfile, _name;
    Thread? _thread;
    volatile bool _stopping;

    /// <summary>Set if the session ends without us asking it to.</summary>
    public string? Failure { get; private set; }

    public EtwNetworkTrace(Action<NetworkEvent> onEvent)
    {
        _onEvent = onEvent;
        _callback = OnRecord;
    }

    static IntPtr NewProperties()
    {
        var p = Marshal.AllocHGlobal(BufferBytes);
        Marshal.Copy(new byte[BufferBytes], 0, p, BufferBytes);
        Marshal.WriteInt32(p, 0, BufferBytes);      // Wnode.BufferSize
        Marshal.WriteInt32(p, 40, 1);               // Wnode.ClientContext: QPC timestamps
        Marshal.WriteInt32(p, 44, 0x00020000);      // Wnode.Flags: WNODE_FLAG_TRACED_GUID
        Marshal.WriteInt32(p, 48, 64);              // BufferSize in KB
        Marshal.WriteInt32(p, 52, 16);              // MinimumBuffers
        Marshal.WriteInt32(p, 56, 64);              // MaximumBuffers
        Marshal.WriteInt32(p, 64, 0x00000100);      // LogFileMode: real time
        Marshal.WriteInt32(p, 68, 1);               // FlushTimer: 1 second
        Marshal.WriteInt32(p, 116, PropertiesSize); // LoggerNameOffset
        return p;
    }

    static int Control(int code, Action<IntPtr>? read = null)
    {
        var p = NewProperties();
        try
        {
            int rc = ControlTraceW(0, SessionName, p, code);
            if (rc == 0) read?.Invoke(p);
            return rc;
        }
        finally { Marshal.FreeHGlobal(p); }
    }

    public void Start()
    {
        Control(1 /* stop */); // a session left behind by a crash would block the new one

        var properties = NewProperties();
        try
        {
            int rc = StartTraceW(out _session, SessionName, properties);
            if (rc != 0) throw new Win32Exception(rc);
        }
        finally { Marshal.FreeHGlobal(properties); }

        try
        {
            var guid = Provider;
            int rc = EnableTraceEx2(_session, ref guid, 1, 5, 0x10 | 0x20 /* IPv4, IPv6 */, 0, 0, IntPtr.Zero);
            if (rc != 0) throw new Win32Exception(rc);

            _name = Marshal.StringToHGlobalUni(SessionName);
            _logfile = Marshal.AllocHGlobal(LogfileSize);
            Marshal.Copy(new byte[LogfileSize], 0, _logfile, LogfileSize);
            Marshal.WriteIntPtr(_logfile, 8, _name);                 // LoggerName
            Marshal.WriteInt32(_logfile, 28, 0x00000100 | 0x10000000); // real time, EVENT_RECORD
            Marshal.WriteIntPtr(_logfile, 424, Marshal.GetFunctionPointerForDelegate(_callback));

            _consumer = OpenTraceW(_logfile);
            if (_consumer == ulong.MaxValue) throw new Win32Exception(Marshal.GetLastWin32Error());
        }
        catch
        {
            Dispose();
            throw;
        }

        _thread = new Thread(() =>
        {
            int rc = ProcessTrace(new[] { _consumer }, 1, IntPtr.Zero, IntPtr.Zero);
            if (!_stopping) Failure = $"The network trace stopped unexpectedly (code {rc}).";
        }) { IsBackground = true, Name = "ETW consumer" };
        _thread.Start();
    }

    /// <summary>Events Windows dropped because buffers were full. Non-zero means totals are low.</summary>
    public long LostEvents
    {
        get
        {
            long lost = 0;
            Control(0 /* query */, p => lost = (uint)Marshal.ReadInt32(p, 88) + (uint)Marshal.ReadInt32(p, 100));
            return lost;
        }
    }

    void OnRecord(IntPtr record)
    {
        try
        {
            // The provider GUID is at offset 24 of the EVENT_HEADER.
            if (Marshal.PtrToStructure<Guid>(record + 24) != Provider) return;
            int id = (ushort)Marshal.ReadInt16(record, 40);
            int length = (ushort)Marshal.ReadInt16(record, 86);
            if (length is < 20 or > 128) return;
            Span<byte> data = stackalloc byte[length];
            var source = Marshal.ReadIntPtr(record, 96);
            for (int i = 0; i < length; i++) data[i] = Marshal.ReadByte(source, i);
            var parsed = KernelPayload.Parse(id, data);
            if (parsed != null) _onEvent(parsed);
        }
        catch (Exception ex) // an exception must not cross back into native code
        {
            Log.Error("ETW event handling failed", ex);
        }
    }

    public void Dispose()
    {
        _stopping = true;
        if (_session != 0) Control(1 /* stop */);
        _session = 0;
        if (_consumer != ulong.MaxValue) CloseTrace(_consumer);
        _consumer = ulong.MaxValue;
        bool ended = _thread?.Join(3000) ?? true;
        _thread = null;
        // Only free memory the consumer can no longer touch.
        if (ended)
        {
            if (_logfile != IntPtr.Zero) Marshal.FreeHGlobal(_logfile);
            if (_name != IntPtr.Zero) Marshal.FreeHGlobal(_name);
            _logfile = _name = IntPtr.Zero;
        }
    }
}
