using System.Runtime.InteropServices;
using System.Text;
using BlackoutButler.Core.Logging;
using BlackoutButler.Core.Ups;
using Microsoft.Win32.SafeHandles;

namespace BlackoutButler.Win;

/// <summary>Raw USB HID access through hid.dll / SetupAPI.</summary>
internal static class Hid
{
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll")] static extern bool HidD_GetAttributes(SafeFileHandle h, ref HIDD_ATTRIBUTES a);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr pp);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr pp);
    [DllImport("hid.dll")] static extern bool HidD_GetProductString(SafeFileHandle h, byte[] b, int len);
    [DllImport("hid.dll")] static extern bool HidD_GetManufacturerString(SafeFileHandle h, byte[] b, int len);
    [DllImport("hid.dll")] internal static extern bool HidD_GetFeature(SafeFileHandle h, byte[] b, int len);
    [DllImport("hid.dll")] internal static extern bool HidD_SetFeature(SafeFileHandle h, byte[] b, int len);
    [DllImport("hid.dll")] internal static extern bool HidD_GetInputReport(SafeFileHandle h, byte[] b, int len);
    [DllImport("hid.dll")] internal static extern bool HidD_SetOutputReport(SafeFileHandle h, byte[] b, int len);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr pp, out HIDP_CAPS caps);
    [DllImport("hid.dll")] static extern int HidP_GetButtonCaps(int type, byte[] caps, ref ushort len, IntPtr pp);
    [DllImport("hid.dll")] static extern int HidP_GetValueCaps(int type, byte[] caps, ref ushort len, IntPtr pp);

    [DllImport("setupapi.dll", SetLastError = true)] static extern IntPtr SetupDiGetClassDevsW(ref Guid g, IntPtr en, IntPtr hwnd, int flags);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid g, int idx, ref SP_DID d);
    [DllImport("setupapi.dll", SetLastError = true)] static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref SP_DID d, IntPtr detail, int size, out int req, IntPtr info);
    [DllImport("setupapi.dll")] static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    [StructLayout(LayoutKind.Sequential)] struct SP_DID { public int cbSize; public Guid ClassGuid; public int Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] struct HIDD_ATTRIBUTES { public int Size; public ushort VendorID, ProductID, Version; }
    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InLen, OutLen, FeatLen;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort LinkNodes, InButtonCaps, InValueCaps, InDataIdx, OutButtonCaps, OutValueCaps, OutDataIdx, FeatButtonCaps, FeatValueCaps, FeatDataIdx;
    }

    const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000, SHARE_RW = 3, OPEN_EXISTING = 3, FILE_FLAG_OVERLAPPED = 0x40000000;
    const int HidP_Input = 0, HidP_Feature = 2, CapsSize = 72;

    public static List<string> Paths()
    {
        var list = new List<string>();
        HidD_GetHidGuid(out var g);
        var set = SetupDiGetClassDevsW(ref g, IntPtr.Zero, IntPtr.Zero, 0x12);
        if (set == new IntPtr(-1)) return list;
        try
        {
            for (int i = 0; ; i++)
            {
                var d = new SP_DID { cbSize = Marshal.SizeOf<SP_DID>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref d)) break;
                SetupDiGetDeviceInterfaceDetailW(set, ref d, IntPtr.Zero, 0, out int req, IntPtr.Zero);
                if (req <= 0) continue;
                var buf = Marshal.AllocHGlobal(req);
                try
                {
                    Marshal.WriteInt32(buf, IntPtr.Size == 8 ? 8 : 6);
                    if (SetupDiGetDeviceInterfaceDetailW(set, ref d, buf, req, out _, IntPtr.Zero))
                        list.Add(Marshal.PtrToStringUni(buf + 4)!);
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return list;
    }

    static string Str(byte[] b) { var s = Encoding.Unicode.GetString(b); int z = s.IndexOf('\0'); return (z >= 0 ? s[..z] : s).Trim(); }

    /// <summary>Every HID collection with its ids. Keyboards/mice are read with no access rights (info only).</summary>
    public static List<HidDeviceInfo> Enumerate()
    {
        var list = new List<HidDeviceInfo>();
        foreach (var path in Paths())
        {
            try
            {
                using var h = CreateFileW(path, 0, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                if (h.IsInvalid) continue;
                var a = new HIDD_ATTRIBUTES { Size = Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                if (!HidD_GetAttributes(h, ref a)) continue;
                ushort page = 0, usage = 0;
                if (HidD_GetPreparsedData(h, out var pp))
                {
                    try { HidP_GetCaps(pp, out var caps); page = caps.UsagePage; usage = caps.Usage; }
                    finally { HidD_FreePreparsedData(pp); }
                }
                var pb = new byte[256]; var mb = new byte[256];
                list.Add(new HidDeviceInfo(path, a.VendorID, a.ProductID,
                    HidD_GetProductString(h, pb, pb.Length) ? Str(pb) : "",
                    HidD_GetManufacturerString(h, mb, mb.Length) ? Str(mb) : "", page, usage));
            }
            catch { }
        }
        return list;
    }

    /// <summary>Keyboards, mice, gamepads, touch: never UPS candidates.</summary>
    public static bool IsHumanInput(HidDeviceInfo d) => d.UsagePage == 0x01 && d.Usage is 0x02 or 0x04 or 0x05 or 0x06 or 0x07 or 0x08
                                                      || d.UsagePage is 0x0D or 0x0C;

    public static bool IsPowerDevice(HidDeviceInfo d) => d.UsagePage is 0x84 or 0x85;

    public static HidChannel? Open(HidDeviceInfo d)
    {
        var h = CreateFileW(d.Path, GENERIC_READ | GENERIC_WRITE, SHARE_RW, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }
        try
        {
            if (!HidD_GetPreparsedData(h, out var pp)) { h.Dispose(); return null; }
            try
            {
                HidP_GetCaps(pp, out var caps);
                var inIds = ReportIds(pp, HidP_Input, caps.InButtonCaps, caps.InValueCaps);
                var featIds = ReportIds(pp, HidP_Feature, caps.FeatButtonCaps, caps.FeatValueCaps);
                return new HidChannel(h, d, caps.UsagePage, caps.InLen, caps.OutLen, caps.FeatLen, inIds, featIds);
            }
            finally { HidD_FreePreparsedData(pp); }
        }
        catch { h.Dispose(); throw; }
    }

    static List<byte> ReportIds(IntPtr pp, int type, ushort buttons, ushort values)
    {
        var ids = new SortedSet<byte>();
        if (buttons > 0)
        {
            var b = new byte[buttons * CapsSize]; ushort n = buttons;
            if (HidP_GetButtonCaps(type, b, ref n, pp) >= 0) for (int i = 0; i < n; i++) ids.Add(b[i * CapsSize + 2]);
        }
        if (values > 0)
        {
            var b = new byte[values * CapsSize]; ushort n = values;
            if (HidP_GetValueCaps(type, b, ref n, pp) >= 0) for (int i = 0; i < n; i++) ids.Add(b[i * CapsSize + 2]);
        }
        return ids.ToList();
    }
}

internal sealed class HidChannel : IHidChannel
{
    readonly SafeFileHandle _h;
    readonly FileStream _fs;

    public HidChannel(SafeFileHandle h, HidDeviceInfo d, ushort page, int inLen, int outLen, int featLen, List<byte> inIds, List<byte> featIds)
    {
        _h = h;
        _fs = new FileStream(h, FileAccess.ReadWrite, 0, isAsync: true);
        VendorId = d.VendorId; ProductId = d.ProductId; Product = d.Product; Path = d.Path; UsagePage = page;
        InputLength = inLen; OutputLength = outLen; FeatureLength = featLen;
        InputReportIds = inIds.Count > 0 ? inIds : new List<byte> { 0 };
        FeatureReportIds = featIds;
    }

    public ushort VendorId { get; }
    public ushort ProductId { get; }
    public string Product { get; }
    public string Path { get; }
    public ushort UsagePage { get; }
    public int InputLength { get; }
    public int OutputLength { get; }
    public int FeatureLength { get; }
    public IReadOnlyList<byte> InputReportIds { get; }
    public IReadOnlyList<byte> FeatureReportIds { get; }

    public byte[]? GetFeature(byte id)
    {
        if (FeatureLength <= 0) return null;
        var b = new byte[FeatureLength]; b[0] = id;
        return Hid.HidD_GetFeature(_h, b, b.Length) ? b : null;
    }

    public byte[]? GetInputReport(byte id)
    {
        if (InputLength <= 0) return null;
        var b = new byte[InputLength]; b[0] = id;
        return Hid.HidD_GetInputReport(_h, b, b.Length) ? b : null;
    }

    public byte[]? ReadInput(int timeoutMs)
    {
        if (InputLength <= 0) return null;
        var b = new byte[InputLength];
        using var cts = new CancellationTokenSource(timeoutMs);
        try
        {
            int n = _fs.ReadAsync(b, 0, b.Length, cts.Token).GetAwaiter().GetResult();
            return n > 0 ? b : null;
        }
        catch (OperationCanceledException) { return null; }
        catch (IOException) { return null; }
    }

    public bool SetOutput(byte[] report)
    {
        if (OutputLength <= 0) return false;
        var b = new byte[OutputLength];
        Array.Copy(report, b, Math.Min(report.Length, b.Length));
        if (Hid.HidD_SetOutputReport(_h, b, b.Length)) return true;     // control pipe (SET_REPORT)
        try { _fs.Write(b, 0, b.Length); return true; }                   // interrupt OUT pipe
        catch (Exception ex) { Log.Warn($"HID write failed on {VendorId:X4}:{ProductId:X4}: {ex.Message}"); return false; }
    }

    public bool SetFeature(byte[] report)
    {
        if (FeatureLength <= 0) return false;
        var b = new byte[FeatureLength];
        Array.Copy(report, b, Math.Min(report.Length, b.Length));
        return Hid.HidD_SetFeature(_h, b, b.Length);
    }

    public void Dispose()
    {
        try { _fs.Dispose(); } catch { }
        try { _h.Dispose(); } catch { }
    }
}

internal static class WindowsPower
{
    [StructLayout(LayoutKind.Sequential)]
    struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }

    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS s);

    public static WindowsPowerReading? Read()
    {
        if (!GetSystemPowerStatus(out var s)) return null;
        bool present = s.BatteryFlag != 128 && s.BatteryFlag != 255;
        return new WindowsPowerReading(
            s.ACLineStatus switch { 0 => false, 1 => true, _ => null },
            s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : null,
            s.BatteryLifeTime >= 0 ? s.BatteryLifeTime : null,
            present, (s.BatteryFlag & 2) != 0, (s.BatteryFlag & 4) != 0, (s.BatteryFlag & 8) != 0);
    }
}
