using System.Globalization;
using System.Text;
using BlackoutButler.Core.Ups;

namespace BlackoutButler.Tests;

public enum FakeProtocol { Megatec, Voltronic, ApcSmart, Silent }

/// <summary>
/// Serial UPS simulator. Megatec mode mirrors the real SVC unit probed on COM5 (exact reply formats);
/// Voltronic and APC Smart follow their published protocol documentation.
/// </summary>
public sealed class FakeSerialUps : IUpsLink
{
    public string Name { get; }
    public bool IsOpen { get; private set; }
    public bool Busy { get; set; }
    public FakeProtocol Protocol { get; set; }
    public bool OnBattery { get; set; }
    public bool LowFlag { get; set; }
    public bool Beeper { get; set; } = true;
    public bool Testing { get; set; }
    public string? PendingShutdown { get; private set; }
    public double CellVolts { get; set; } = 2.24;
    public int Load { get; set; } = 19;
    public int Charge { get; set; } = 100;
    public List<string> Sent { get; } = new();

    public FakeSerialUps(FakeProtocol p = FakeProtocol.Megatec, string name = "COM5") { Protocol = p; Name = name; }

    public void Open()
    {
        if (Busy) throw new PortBusyException(Name, new UnauthorizedAccessException());
        IsOpen = true;
    }

    public void Close() => IsOpen = false;
    public void Dispose() => Close();

    public void Send(string command, bool appendCr = true)
    {
        Sent.Add(command);
        if (Protocol != FakeProtocol.Megatec) return;
        if (command == "Q") Beeper = !Beeper;
        else if (command == "T") Testing = true;
        else if (command == "CT") Testing = false;
        else if (command == "C") PendingShutdown = null;
        else if (command.StartsWith('S')) PendingShutdown = command;
    }

    public string? Query(string command, int timeoutMs, bool appendCr = true)
    {
        Sent.Add(command);
        if (!IsOpen) throw new InvalidOperationException("The port is closed.");
        var inv = CultureInfo.InvariantCulture;
        switch (Protocol)
        {
            case FakeProtocol.Silent:
                return null;
            case FakeProtocol.Megatec:
                if (!appendCr) return null;
                return command switch
                {
                    "Q1" => string.Format(inv, "({0} 000.0 219.9 {1:000} 50.2 {2:0.00} 44.0 {3}{4}000{5}{6}{7}",
                        OnBattery ? "000.0" : "243.3", Load, CellVolts, B(OnBattery), B(LowFlag), B(Testing), B(PendingShutdown != null), B(Beeper)),
                    "F" => "#220.0 004 024.0 50.0",
                    "I" => "#222222222222222222222222222R1.00.48  ",
                    _ => "NAK",
                };
            case FakeProtocol.Voltronic:
                if (!appendCr) return null;
                return command switch
                {
                    "Q1" => "NAK",
                    "QPI" => "(PI30",
                    "QMOD" => OnBattery ? "(B" : "(L",
                    "QGS" => string.Format(inv, "({0} 50.0 229.8 50.0 000.0 {1:000} 369.1 356.4 054.0 ---.- 033.4 100000000001", OnBattery ? "000.0" : "234.9", Load),
                    "QBV" => string.Format(inv, "(026.5 02 01 {0:000} 042", Charge),
                    "QRI" => "(230.0 004 048.0 50.0",
                    "QVFW" => "(VERFW:00322.02",
                    _ => "NAK",
                };
            case FakeProtocol.ApcSmart:
                if (appendCr) return null;   // APC ignores CR-terminated Megatec queries
                return command switch
                {
                    "Y" => "SM",
                    "\x01" => "Smart-UPS 1000",
                    "b" => "60.11.I",
                    "Q" => ((OnBattery ? 0x10 : 0x08) | (LowFlag ? 0x40 : 0)).ToString("X2"),
                    "f" => Charge.ToString("000.0", inv),
                    "j" => "0042:",
                    "L" => OnBattery ? "000.0" : "229.6",
                    "O" => "230.4",
                    "P" => Load.ToString("000.0", inv),
                    "F" => "50.00",
                    "C" => "031.5",
                    "B" => "27.36",
                    "W" => "OK",
                    _ => "NA",
                };
        }
        return null;
    }

    static char B(bool b) => b ? '1' : '0';
}

/// <summary>USB HID simulator: Megatec-over-HID (Cypress style) or a vendor device with one status bit.</summary>
public sealed class FakeHid : IHidChannel
{
    public ushort VendorId { get; init; } = 0x0665;
    public ushort ProductId { get; init; } = 0x5161;
    public string Product { get; init; } = "USB UPS";
    public string Path { get; init; } = @"\\?\hid#vid_0665&pid_5161";
    public ushort UsagePage { get; init; } = 0xFFA0;
    public int InputLength { get; init; } = 9;
    public int OutputLength { get; init; } = 9;
    public int FeatureLength { get; init; } = 9;
    public IReadOnlyList<byte> InputReportIds { get; init; } = new byte[] { 0 };
    public IReadOnlyList<byte> FeatureReportIds { get; init; } = new byte[] { 0 };

    public bool MegatecMode { get; init; } = true;
    public bool OnBattery { get; set; }
    public byte Counter { get; set; }
    public double InputVolts { get; set; } = 243.3;
    readonly Queue<byte[]> _in = new();
    readonly StringBuilder _cmd = new();

    public void Dispose() { }

    public bool SetOutput(byte[] report)
    {
        if (!MegatecMode) return false;
        for (int i = 1; i < report.Length; i++)
        {
            if (report[i] == 0) continue;
            _cmd.Append((char)report[i]);
            if (report[i] == '\r')
            {
                var c = _cmd.ToString().TrimEnd('\r');
                _cmd.Clear();
                var reply = c switch
                {
                    "Q1" => $"({(OnBattery ? "000.0" : "243.3")} 000.0 219.9 019 50.2 2.24 44.0 {(OnBattery ? "1" : "0")}0000001\r",
                    "F" => "#220.0 004 024.0 50.0\r",
                    "I" => "#" + "UPSCO".PadRight(15) + " " + "MINI800".PadRight(10) + " " + "V1.0".PadRight(10) + "\r",
                    _ => "",
                };
                var bytes = Encoding.ASCII.GetBytes(reply);
                for (int k = 0; k < bytes.Length; k += 8)
                {
                    var r = new byte[9];
                    Array.Copy(bytes, k, r, 1, Math.Min(8, bytes.Length - k));
                    _in.Enqueue(r);
                }
            }
        }
        return true;
    }

    public bool SetFeature(byte[] report) => false;
    public byte[]? ReadInput(int timeoutMs) => _in.Count > 0 ? _in.Dequeue() : null;

    /// <summary>Vendor device: feature report 5 = [5, counter, 0b0000_0x10 (x = on battery), voltage].</summary>
    public byte[]? GetFeature(byte reportId)
    {
        if (MegatecMode || reportId != 5) return null;
        Counter++;
        return new byte[] { 5, Counter, (byte)(0x10 | (OnBattery ? 0x02 : 0)), (byte)(OnBattery ? 0 : (int)InputVolts) };
    }

    public byte[]? GetInputReport(byte reportId) => null;
}

public sealed class FakeCatalog(params DriverCandidate[] list) : IDriverCatalog
{
    public List<DriverCandidate> List { get; } = list.ToList();
    public IEnumerable<DriverCandidate> Candidates(BlackoutButler.Core.Engine.ConnectionSettings cfg) => List;
}
