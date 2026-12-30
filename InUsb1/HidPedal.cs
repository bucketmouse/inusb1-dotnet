using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace InUsb1;

/// <summary>An open IN-USB-1 handle plus the decoded report layout.</summary>
internal sealed class HidPedal : IDisposable
{
    // Size of HIDP_BUTTON_CAPS on Windows (x86 and x64), used to walk the caps array by hand.
    private const int ButtonCapSize = 76;
    private const int OffsetUsagePage = 0;
    private const int OffsetLinkCollection = 6;
    private const int OffsetIsRange = 12;
    private const int OffsetUsageMin = 56;
    private const int OffsetUsageMax = 58;

    private sealed class UsageGroup
    {
        public ushort UsagePage;
        public ushort LinkCollection;
        public readonly Dictionary<ushort, int> PedalByUsage = new();
    }

    private readonly SafeFileHandle _handle;
    private IntPtr _preparsed;
    private IntPtr _readEvent;
    private readonly List<UsageGroup> _groups = new();

    public string Path { get; }
    public string Product { get; private set; } = "VEC USB Footpedal";
    public int VendorId { get; private set; }
    public int ProductId { get; private set; }
    public int Revision { get; private set; }
    public ushort InputReportLength { get; private set; }
    public int ButtonCount { get; private set; }
    public int AnalogFields { get; private set; }
    public int GroupCount => _groups.Count;

    public string DescribeMap() => string.Join("; ", _groups.Select(g =>
        $"page 0x{g.UsagePage:X2} lc {g.LinkCollection}: " + string.Join(",", g.PedalByUsage.Select(kv => $"usage {kv.Key}->pedal {kv.Value + 1}"))));

    private HidPedal(string path, SafeFileHandle handle)
    {
        Path = path;
        _handle = handle;
    }

    public static HidPedal? TryOpen(out string error)
    {
        error = "";
        foreach (string path in FindInterfacePaths())
        {
            HidPedal? pedal = OpenPath(path, out error);
            if (pedal != null) return pedal;
        }
        if (error.Length == 0) error = "No IN-USB-1 pedal is plugged in";
        return null;
    }

    public static HidPedal? OpenPath(string path, out string error)
    {
        error = "";
        // Overlapped so a pending report read can be cancelled when the app closes.
        SafeFileHandle handle = HidNative.CreateFile(path,
            HidNative.GENERIC_READ | HidNative.GENERIC_WRITE,
            HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE,
            IntPtr.Zero, HidNative.OPEN_EXISTING, HidNative.FILE_FLAG_OVERLAPPED, IntPtr.Zero);

        if (handle.IsInvalid)
        {
            handle.Dispose();
            handle = HidNative.CreateFile(path, HidNative.GENERIC_READ,
                HidNative.FILE_SHARE_READ | HidNative.FILE_SHARE_WRITE,
                IntPtr.Zero, HidNative.OPEN_EXISTING, HidNative.FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        }
        if (handle.IsInvalid)
        {
            error = "Could not open the pedal (error " + Marshal.GetLastWin32Error() + ")";
            handle.Dispose();
            return null;
        }

        var pedal = new HidPedal(path, handle);
        try
        {
            pedal.Initialize();
            return pedal;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            pedal.Dispose();
            return null;
        }
    }

    private static IEnumerable<string> FindInterfacePaths()
    {
        var paths = new List<string>();
        HidNative.HidD_GetHidGuid(out Guid hidGuid);
        IntPtr set = HidNative.SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero,
            HidNative.DIGCF_PRESENT | HidNative.DIGCF_DEVICEINTERFACE);
        if (set == IntPtr.Zero || set == new IntPtr(-1)) return paths;

        try
        {
            var data = new HidNative.SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf<HidNative.SP_DEVICE_INTERFACE_DATA>() };
            for (int index = 0; HidNative.SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, index, ref data); index++)
            {
                HidNative.SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out int required, IntPtr.Zero);
                if (required <= 0) continue;

                IntPtr buffer = Marshal.AllocHGlobal(required);
                try
                {
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!HidNative.SetupDiGetDeviceInterfaceDetail(set, ref data, buffer, required, out _, IntPtr.Zero)) continue;
                    string? path = Marshal.PtrToStringUni(buffer + 4);
                    if (path == null) continue;
                    if (!path.Contains("vid_05f3", StringComparison.OrdinalIgnoreCase)) continue;
                    if (!path.Contains("pid_00ff", StringComparison.OrdinalIgnoreCase)) continue;
                    paths.Add(path);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        finally
        {
            HidNative.SetupDiDestroyDeviceInfoList(set);
        }
        return paths;
    }

    private void Initialize()
    {
        var attributes = new HidNative.HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HidNative.HIDD_ATTRIBUTES>() };
        if (HidNative.HidD_GetAttributes(_handle, ref attributes))
        {
            VendorId = attributes.VendorID;
            ProductId = attributes.ProductID;
            Revision = attributes.VersionNumber;
        }
        if (VendorId != PedalDevice.VendorId || ProductId != PedalDevice.ProductId)
            throw new InvalidOperationException("That HID device is not an IN-USB-1 pedal");

        var nameBuffer = new byte[256];
        if (HidNative.HidD_GetProductString(_handle, nameBuffer, nameBuffer.Length))
        {
            string name = Encoding.Unicode.GetString(nameBuffer).Split('\0')[0].Trim();
            if (name.Length > 0) Product = name;
        }

        if (!HidNative.HidD_GetPreparsedData(_handle, out _preparsed) || _preparsed == IntPtr.Zero)
            throw new InvalidOperationException("The pedal's report layout could not be read");

        var caps = new HidNative.HIDP_CAPS { Reserved = new ushort[17] };
        int status = HidNative.HidP_GetCaps(_preparsed, ref caps);
        if (status != HidNative.HIDP_STATUS_SUCCESS)
            throw new InvalidOperationException("The pedal's capabilities could not be read");

        InputReportLength = caps.InputReportByteLength;
        // shortcut: analog value fields are counted but not decoded (this IN-USB-1 has none); upgrade if a revision with value caps appears.
        AnalogFields = caps.NumberInputValueCaps;
        ReadButtonMap(caps);

        if (InputReportLength == 0 || _groups.Count == 0)
            throw new InvalidOperationException("The pedal did not describe any readable buttons");

        _readEvent = HidNative.CreateEvent(IntPtr.Zero, true, false, IntPtr.Zero);
        if (_readEvent == IntPtr.Zero)
            throw new InvalidOperationException("Could not prepare the pedal reader (error " + Marshal.GetLastWin32Error() + ")");
    }

    private void ReadButtonMap(HidNative.HIDP_CAPS caps)
    {
        int count = caps.NumberInputButtonCaps;
        if (count <= 0) return;

        var buffer = new byte[ButtonCapSize * count];
        int length = count;
        int status = HidNative.HidP_GetButtonCaps(HidNative.HIDP_INPUT, buffer, ref length, _preparsed);
        if (status != HidNative.HIDP_STATUS_SUCCESS)
            throw new InvalidOperationException("The pedal's buttons could not be read (0x" + status.ToString("X8") + ")");

        int nextPedal = 0;
        for (int capIndex = 0; capIndex < length && nextPedal < PedalDevice.PedalCount; capIndex++)
        {
            int offset = capIndex * ButtonCapSize;
            ushort usagePage = BitConverter.ToUInt16(buffer, offset + OffsetUsagePage);
            ushort linkCollection = BitConverter.ToUInt16(buffer, offset + OffsetLinkCollection);
            bool isRange = buffer[offset + OffsetIsRange] != 0;
            ushort usageMin = BitConverter.ToUInt16(buffer, offset + OffsetUsageMin);
            ushort usageMax = isRange ? BitConverter.ToUInt16(buffer, offset + OffsetUsageMax) : usageMin;

            UsageGroup? group = _groups.FirstOrDefault(g => g.UsagePage == usagePage && g.LinkCollection == linkCollection);
            if (group == null)
            {
                group = new UsageGroup { UsagePage = usagePage, LinkCollection = linkCollection };
                _groups.Add(group);
            }

            for (int usage = usageMin; usage <= usageMax && nextPedal < PedalDevice.PedalCount; usage++)
            {
                if (group.PedalByUsage.ContainsKey((ushort)usage)) continue;
                group.PedalByUsage[(ushort)usage] = nextPedal++;
                ButtonCount++;
            }
        }
    }

    /// <summary>
    /// Waits for the next input report the pedal sends over its interrupt endpoint.
    /// The pedal only sends a report when a switch changes; GET_REPORT is not used because
    /// this pedal answers it with zeros (and Windows documents it as unfit for reading input).
    /// Throws OperationCanceledException when cancel fires, IOException when the pedal goes away.
    /// </summary>
    public byte[] ReadReport(CancellationToken cancel)
    {
        var report = new byte[InputReportLength];
        HidNative.ResetEvent(_readEvent);
        var overlapped = new HidNative.OVERLAPPED { hEvent = _readEvent };
        int read;

        if (HidNative.ReadFile(_handle, report, report.Length, out read, ref overlapped))
        {
            if (read <= 0) throw new IOException("The pedal sent an empty report");
            return read == report.Length ? report : report[..read];
        }

        int error = Marshal.GetLastWin32Error();
        if (error != HidNative.ERROR_IO_PENDING)
            throw new IOException("The pedal stopped sending reports (error " + error + ")");

        while (HidNative.WaitForSingleObject(_readEvent, 100) != HidNative.WAIT_OBJECT_0)
        {
            if (!cancel.IsCancellationRequested) continue;
            HidNative.CancelIoEx(_handle, IntPtr.Zero);
            HidNative.GetOverlappedResult(_handle, ref overlapped, out _, true);
            throw new OperationCanceledException(cancel);
        }

        if (!HidNative.GetOverlappedResult(_handle, ref overlapped, out read, false))
        {
            error = Marshal.GetLastWin32Error();
            if (cancel.IsCancellationRequested) throw new OperationCanceledException(cancel);
            throw new IOException("The pedal stopped sending reports (error " + error + ")");
        }
        if (read <= 0) throw new IOException("The pedal sent an empty report");
        return read == report.Length ? report : report[..read];
    }

    /// <summary>Builds the snapshot the UI reads, reusing one place for every reading.</summary>
    public PedalSnapshot ToSnapshot(byte[] report, bool[] pressed) =>
        new(true, Product, VendorId, ProductId, Revision, InputReportLength, pressed, report, ButtonCount, AnalogFields);

    /// <summary>Turns one raw input report into the pressed state of the three pedals.</summary>
    public bool[] Decode(byte[] report)
    {
        var pressed = new bool[PedalDevice.PedalCount];
        foreach (UsageGroup group in _groups)
        {
            var usages = new ushort[Math.Max(group.PedalByUsage.Count, 8)];
            int length = usages.Length;
            int status = HidNative.HidP_GetUsages(HidNative.HIDP_INPUT, group.UsagePage, group.LinkCollection,
                usages, ref length, _preparsed, report, report.Length);
            if (status != HidNative.HIDP_STATUS_SUCCESS) continue;

            int returned = Math.Min(length, usages.Length);
            for (int i = 0; i < returned; i++)
            {
                if (group.PedalByUsage.TryGetValue(usages[i], out int pedal)) pressed[pedal] = true;
            }
        }
        return pressed;
    }

    public void Dispose()
    {
        if (_readEvent != IntPtr.Zero)
        {
            HidNative.CloseHandle(_readEvent);
            _readEvent = IntPtr.Zero;
        }
        if (_preparsed != IntPtr.Zero)
        {
            HidNative.HidD_FreePreparsedData(_preparsed);
            _preparsed = IntPtr.Zero;
        }
        _handle.Dispose();
    }
}
