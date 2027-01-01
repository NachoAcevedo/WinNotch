using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace PersonalCards.BatteryManager;

/// <summary>One HID collection, as hidapi's hid_enumerate() describes it.</summary>
internal sealed record HidInfo(string Path, int Vid, int Pid, int Page, int Usage, int Interface,
    string Serial, string Product, int FeatureLength, int OutputLength)
{
    /// <summary>Bluetooth HID paths carry the service GUID and the "VID&amp;" spelling; USB ones use "VID_".</summary>
    public bool IsBluetooth => Path.Contains("vid&", StringComparison.OrdinalIgnoreCase) ||
        Path.Contains("{00001124-0000-1000-8000-00805f9b34fb}", StringComparison.OrdinalIgnoreCase);

    /// <summary>Device instance taken from the path, without the collection number.</summary>
    public string Instance
    {
        get
        {
            var parts = Path.Split('#');
            if (parts.Length <= 2) return "";
            string instance = parts[2].ToLowerInvariant();
            int collection = instance.LastIndexOf('&');
            return collection < 0 ? instance : instance[..collection];
        }
    }

    public bool Is(int page, int usage) => Page == page && Usage == usage;
}

/// <summary>HID access for one scan: each vendor is enumerated once, and only its own collections are
/// opened. Every wait ends early when the scan is cancelled.</summary>
internal partial class HidBus(CancellationToken token)
{
    private readonly Dictionary<int, IReadOnlyList<HidInfo>> _vendors = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    public CancellationToken Token => token;
    public bool PlayStationFullMode { get; init; }
    public virtual double Now => _clock.Elapsed.TotalSeconds;

    public virtual void Sleep(double seconds)
    {
        token.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds));
        token.ThrowIfCancellationRequested();
    }

    public virtual IReadOnlyList<HidInfo> Enumerate(int vid)
    {
        token.ThrowIfCancellationRequested();
        if (_vendors.TryGetValue(vid, out var known)) return known;
        return _vendors[vid] = HidNative.InterfacePaths()
            .Where(path => PathVid().Matches(path).Any(match => Convert.ToInt32(match.Groups[1].Value[^4..], 16) == vid))
            .Select(HidNative.Describe).OfType<HidInfo>().Where(info => info.Vid == vid).ToList();
    }

    /// <exception cref="IOException">The collection cannot be opened.</exception>
    public virtual HidDevice Open(string path) => new(path, token);

    public HidDevice? TryOpen(string path)
    {
        try { return Open(path); }
        catch (IOException) { return null; }
    }

    // USB paths say "VID_054C"; Bluetooth ones "VID&0002054C" (the vendor id is the low four digits).
    [GeneratedRegex("vid[_&]([0-9a-f]{4,8})", RegexOptions.IgnoreCase)]
    private static partial Regex PathVid();
}

/// <summary>An open collection with the semantics of hidapi on Windows: Write and SendFeature return -1 when
/// refused, Read returns an empty array on timeout, and read failures throw IOException.</summary>
internal class HidDevice : IDisposable
{
    private readonly CancellationToken _token;
    private readonly SafeFileHandle? _handle;
    private readonly int _inputLength, _outputLength, _featureLength;
    private Transfer? _read;

    protected HidDevice() { }

    public HidDevice(string path, CancellationToken token)
    {
        _token = token;
        token.ThrowIfCancellationRequested();
        // Windows keeps keyboards and mice to itself: without read/write access feature reports still work.
        var handle = HidNative.CreateFile(path, 0xC0000000, 3, 0, 3, 0x40000000, 0);
        if (handle.IsInvalid) handle = HidNative.CreateFile(path, 0, 3, 0, 3, 0x40000000, 0);
        if (handle.IsInvalid) throw new IOException("open", new Win32Exception());
        if (!HidNative.HidD_SetNumInputBuffers(handle, 64) || HidNative.GetCaps(handle) is not { } caps)
        {
            handle.Dispose();
            throw new IOException("open");
        }
        _handle = handle;
        (_inputLength, _outputLength, _featureLength) =
            (caps.InputReportByteLength, caps.OutputReportByteLength, caps.FeatureReportByteLength);
    }

    /// <summary>Win32 error of the last refused write.</summary>
    public int WriteError { get; protected set; }

    public virtual int Write(byte[] data)
    {
        // Windows wants the length of the longest report of the collection.
        if (data.Length < _outputLength) Array.Resize(ref data, _outputLength);
        using var transfer = new Transfer(data.Length);
        Marshal.Copy(data, 0, transfer.Buffer, data.Length);
        bool started = HidNative.WriteFile(_handle!, transfer.Buffer, data.Length, 0, transfer.Overlapped);
        int written = transfer.Finish(_handle!, started, 1000, _token, out int error);
        WriteError = error;
        return written;
    }

    public virtual byte[] Read(int maxLength, int timeoutMs = 0)
    {
        _token.ThrowIfCancellationRequested();
        if (_read is null)
        {
            var transfer = new Transfer(Math.Max(_inputLength, 1));
            if (!HidNative.ReadFile(_handle!, transfer.Buffer, _inputLength, 0, transfer.Overlapped) &&
                Marshal.GetLastPInvokeError() != HidNative.IoPending)
            {
                transfer.Dispose();
                throw new IOException("read");
            }
            _read = transfer;
        }
        if (!_read.Wait(timeoutMs, _token)) return [];       // the read stays pending for the next call
        using var done = _read;
        _read = null;
        if (!HidNative.GetOverlappedResult(_handle!, done.Overlapped, out int count, false)) throw new IOException("read");
        // Without report ids Windows still puts a 0 in front; hidapi leaves it out.
        int skip = count > 0 && Marshal.ReadByte(done.Buffer) == 0 ? 1 : 0;
        var report = new byte[Math.Min(maxLength, count - skip)];
        Marshal.Copy(done.Buffer + skip, report, 0, report.Length);
        return report;
    }

    public virtual int SendFeature(byte[] report)
    {
        _token.ThrowIfCancellationRequested();
        int length = report.Length;
        if (length < _featureLength) Array.Resize(ref report, _featureLength);
        return HidNative.HidD_SetFeature(_handle!, report, report.Length) ? length : -1;
    }

    public virtual byte[] GetFeature(byte id, int length) => GetReport(0xB0192, id, length);
    public virtual byte[] GetInput(byte id, int length) => GetReport(0xB01A2, id, length);

    public byte[]? TryGetFeature(byte id, int length)
    {
        try { return GetFeature(id, length); }
        catch (IOException) { return null; }
    }

    private byte[] GetReport(uint ioctl, byte id, int length)
    {
        using var transfer = new Transfer(length);
        Marshal.WriteByte(transfer.Buffer, id);
        bool started = HidNative.DeviceIoControl(_handle!, ioctl, transfer.Buffer, length, transfer.Buffer, length, 0, transfer.Overlapped);
        int count = transfer.Finish(_handle!, started, Timeout.Infinite, _token, out _);
        if (count < 0) throw new IOException("get report");
        if (Marshal.ReadByte(transfer.Buffer) == 0) count++;  // the count leaves out the 0 in front
        var report = new byte[Math.Min(count, length)];
        Marshal.Copy(transfer.Buffer, report, 0, report.Length);
        return report;
    }

    public virtual void Dispose()
    {
        if (_read is { } pending)
        {
            pending.Cancel(_handle!);
            pending.Dispose();
            _read = null;
        }
        _handle?.Dispose();
    }

    /// <summary>Buffer, OVERLAPPED and event of one I/O request, in unmanaged memory.</summary>
    private sealed class Transfer : IDisposable
    {
        private readonly ManualResetEvent _done = new(false);
        private bool _abandoned;

        public Transfer(int size)
        {
            Buffer = Marshal.AllocHGlobal(size);
            for (int i = 0; i < size; i++) Marshal.WriteByte(Buffer, i, 0);
            Overlapped = Marshal.AllocHGlobal(Marshal.SizeOf<NativeOverlapped>());
            Marshal.StructureToPtr(new NativeOverlapped { EventHandle = _done.SafeWaitHandle.DangerousGetHandle() }, Overlapped, false);
        }

        public nint Buffer { get; }
        public nint Overlapped { get; }

        public bool Wait(int timeoutMs, CancellationToken token)
        {
            int index = WaitHandle.WaitAny([_done, token.WaitHandle], timeoutMs);
            token.ThrowIfCancellationRequested();
            return index == 0;
        }

        /// <summary>Waits for a request that was just issued: the bytes transferred, or -1.</summary>
        public int Finish(SafeFileHandle handle, bool started, int timeoutMs, CancellationToken token, out int error)
        {
            error = started ? 0 : Marshal.GetLastPInvokeError();
            if (!started && error != HidNative.IoPending) return -1;
            bool done = false;
            try { done = Wait(timeoutMs, token); }
            finally { if (!done) Cancel(handle); }
            error = 0;
            if (done && HidNative.GetOverlappedResult(handle, Overlapped, out int count, false)) return count;
            error = done ? Marshal.GetLastPInvokeError() : 1460;   // ERROR_TIMEOUT
            return -1;
        }

        public void Cancel(SafeFileHandle handle)
        {
            HidNative.CancelIoEx(handle, Overlapped);
            // A driver that does not give the request back still owns this memory: leak it instead.
            _abandoned = !_done.WaitOne(1000);
        }

        public void Dispose()
        {
            if (_abandoned) { GC.SuppressFinalize(_done.SafeWaitHandle); return; }
            Marshal.FreeHGlobal(Buffer);
            Marshal.FreeHGlobal(Overlapped);
            _done.Dispose();
        }
    }
}

internal static partial class HidNative
{
    public const int IoPending = 997;
    private static readonly Guid HidInterface = new("4d1e55b2-f16f-11cf-88cb-001111000030");

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    public struct Caps
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Attributes { public int Size; public ushort Vid, Pid, Version; }

    /// <summary>Present HID interfaces, listed without opening any device.</summary>
    public static string[] InterfacePaths()
    {
        var guid = HidInterface;
        for (int attempt = 0; attempt < 4; attempt++)        // the list can grow between the two calls
        {
            if (CM_Get_Device_Interface_List_Size(out int size, guid, null, 0) != 0) break;
            var buffer = new char[size + 1];
            int result = CM_Get_Device_Interface_List(guid, null, buffer, buffer.Length, 0);
            if (result == 0) return DeviceNode.SplitList(buffer);
            if (result != 0x1A) break;                       // CR_BUFFER_SMALL
        }
        throw new IOException("No se pudo listar los dispositivos HID.");
    }

    public static Caps? GetCaps(SafeFileHandle handle)
    {
        if (!HidD_GetPreparsedData(handle, out nint data)) return null;
        try { return HidP_GetCaps(data, out var caps) == 0x00110000 ? caps : null; }
        finally { HidD_FreePreparsedData(data); }
    }

    /// <summary>Attributes of one collection, read through a handle without read or write access.
    /// Null if it cannot be opened right now.</summary>
    public static HidInfo? Describe(string path)
    {
        using var handle = CreateFile(path, 0, 3, 0, 3, 0x40000000, 0);
        var ids = new Attributes { Size = Marshal.SizeOf<Attributes>() };
        if (handle.IsInvalid || !HidD_GetAttributes(handle, ref ids)) return null;
        var caps = GetCaps(handle);

        // The bus comes from the parent node. Strings longer than 126 characters upset some USB devices.
        uint node = DeviceNode.Parent(DeviceNode.FromInterface(path));
        string? bus = DeviceNode.Strings(node, DeviceNode.CompatibleIds).Select(id =>
            id.Contains("USB", StringComparison.OrdinalIgnoreCase) ? "USB"
            : id.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase) ? "BT"
            : id.Contains("BTHLEDEVICE", StringComparison.OrdinalIgnoreCase) ? "BLE" : null).FirstOrDefault(id => id != null);
        var text = new char[bus == "USB" ? 126 : 256];
        string serial = HidD_GetSerialNumberString(handle, text, text.Length * 2) ? DeviceNode.Trim(text) : "";
        Array.Clear(text);
        string product = HidD_GetProductString(handle, text, text.Length * 2) ? DeviceNode.Trim(text) : "";

        int number = -1;
        if (bus == "USB")
        {
            if (DeviceNode.Id(node).Contains("IG_", StringComparison.OrdinalIgnoreCase)) node = DeviceNode.Parent(node);
            number = DeviceNode.Strings(node, DeviceNode.HardwareIds).Select(id => InterfaceNumber().Match(id))
                .Where(match => match.Success).Select(match => Convert.ToInt32(match.Groups[1].Value, 16)).FirstOrDefault(-1);
            if (serial.Length == 0)
            {
                // The instance id of the USB device ends in its serial number, unless it has a '&'.
                string id = DeviceNode.Id(number < 0 ? node : DeviceNode.Parent(node));
                string last = id[(id.LastIndexOf('\\') + 1)..].ToUpperInvariant();
                if (!last.Contains('&')) serial = last;
            }
            if (number < 0) number = 0;
        }
        else if (bus == "BLE")
        {
            if (serial.Length == 0) serial = DeviceNode.Text(node, DeviceNode.BluetoothAddress) ?? "";
            if (product.Length == 0)
                product = DeviceNode.Text(node, DeviceNode.BluetoothModel) ??
                    DeviceNode.Text(DeviceNode.Parent(node), DeviceNode.Name) ?? "";
        }
        return new HidInfo(path, ids.Vid, ids.Pid, caps?.UsagePage ?? 0, caps?.Usage ?? 0, number, serial, product,
            caps?.FeatureReportByteLength ?? -1, caps?.OutputReportByteLength ?? -1);
    }

    [GeneratedRegex("MI_([0-9A-F]{1,4})", RegexOptions.IgnoreCase)]
    private static partial Regex InterfaceNumber();

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFile(string path, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool ReadFile(SafeFileHandle handle, nint buffer, int length, nint count, nint overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool WriteFile(SafeFileHandle handle, nint buffer, int length, nint count, nint overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(SafeFileHandle handle, uint code, nint input, int inputLength, nint output, int outputLength, nint count, nint overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetOverlappedResult(SafeFileHandle handle, nint overlapped, out int count, bool wait);
    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CancelIoEx(SafeFileHandle handle, nint overlapped);

    [DllImport("hid.dll")] private static extern bool HidD_GetAttributes(SafeFileHandle handle, ref Attributes attributes);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out nint data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(nint data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(nint data, out Caps caps);
    [DllImport("hid.dll")] public static extern bool HidD_SetNumInputBuffers(SafeFileHandle handle, int count);
    [DllImport("hid.dll")] public static extern bool HidD_SetFeature(SafeFileHandle handle, byte[] report, int length);
    [DllImport("hid.dll", CharSet = CharSet.Unicode)] private static extern bool HidD_GetSerialNumberString(SafeFileHandle handle, [Out] char[] text, int bytes);
    [DllImport("hid.dll", CharSet = CharSet.Unicode)] private static extern bool HidD_GetProductString(SafeFileHandle handle, [Out] char[] text, int bytes);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_Size(out int length, in Guid category, string? device, int flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List(in Guid category, string? device, [Out] char[] buffer, int length, int flags);
}

/// <summary>Plug and Play nodes and their properties (cfgmgr32).</summary>
internal static class DeviceNode
{
    [StructLayout(LayoutKind.Sequential)]
    public readonly struct Key(string category, int id)
    {
        private readonly Guid _category = new(category);
        private readonly int _id = id;
    }

    public static readonly Key InstanceId = new("78c34fc8-104a-4aca-9ea4-524d52996e57", 256);
    public static readonly Key HardwareIds = new("a45c254e-df1c-4efd-8020-67d146a850e0", 3);
    public static readonly Key CompatibleIds = new("a45c254e-df1c-4efd-8020-67d146a850e0", 4);
    public static readonly Key Name = new("b725f130-47ef-101a-a5f1-02608c9eebac", 10);
    public static readonly Key BluetoothAddress = new("2bd67d8b-8beb-48d5-87e0-6cda3428040a", 1);
    public static readonly Key BluetoothModel = new("2bd67d8b-8beb-48d5-87e0-6cda3428040a", 5);

    public static uint FromInterface(string path)
    {
        int length = 0;
        CM_Get_Device_Interface_Property(path, InstanceId, out _, null, ref length, 0);
        var data = new byte[length];
        return length > 0 && CM_Get_Device_Interface_Property(path, InstanceId, out _, data, ref length, 0) == 0
            ? FromId(Encoding.Unicode.GetString(data).TrimEnd('\0')) : 0;
    }

    public static uint FromId(string id) => CM_Locate_DevNode(out uint node, id, 0) == 0 ? node : 0;
    public static uint Parent(uint node) => node != 0 && CM_Get_Parent(out uint parent, node, 0) == 0 ? parent : 0;
    public static string Id(uint node) => Text(node, InstanceId) ?? "";
    public static bool IsOk(uint node) => CM_Get_DevNode_Status(out _, out int problem, node, 0) == 0 && problem == 0;

    public static byte[]? Value(uint node, Key key)
    {
        int length = 0;
        if (node == 0) return null;
        CM_Get_DevNode_Property(node, key, out _, null, ref length, 0);
        if (length == 0) return null;
        var data = new byte[length];
        return CM_Get_DevNode_Property(node, key, out _, data, ref length, 0) == 0 ? data : null;
    }

    public static string? Text(uint node, Key key) =>
        Value(node, key) is { } data ? Encoding.Unicode.GetString(data).TrimEnd('\0') : null;
    public static string[] Strings(uint node, Key key) =>
        Value(node, key) is { } data ? SplitList(Encoding.Unicode.GetChars(data)) : [];

    /// <summary>Instance ids of the present devices of one enumerator, such as BTHENUM.</summary>
    public static string[] Present(string enumerator)
    {
        const int flags = 0x101;                             // FILTER_ENUMERATOR | FILTER_PRESENT
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (CM_Get_Device_ID_List_Size(out int size, enumerator, flags) != 0) return [];
            var buffer = new char[size + 1];
            int result = CM_Get_Device_ID_List(enumerator, buffer, buffer.Length, flags);
            if (result == 0) return SplitList(buffer);
            if (result != 0x1A) return [];
        }
        return [];
    }

    public static string[] SplitList(char[] list) => new string(list).Split('\0', StringSplitOptions.RemoveEmptyEntries);
    public static string Trim(char[] text) => new string(text).Split('\0')[0];

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_PropertyW", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_Property(string path, in Key key, out int type, byte[]? data, ref int length, int flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_PropertyW")]
    private static extern int CM_Get_DevNode_Property(uint node, in Key key, out int type, byte[]? data, ref int length, int flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Locate_DevNodeW", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNode(out uint node, string id, int flags);
    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_Parent(out uint parent, uint node, int flags);
    [DllImport("cfgmgr32.dll")]
    private static extern int CM_Get_DevNode_Status(out int status, out int problem, uint node, int flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_List_SizeW", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List_Size(out int length, string filter, int flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_ID_ListW", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_ID_List(string filter, [Out] char[] buffer, int length, int flags);
}
