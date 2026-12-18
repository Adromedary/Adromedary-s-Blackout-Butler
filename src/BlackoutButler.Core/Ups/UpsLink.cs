using System.Diagnostics;
using System.IO.Ports;
using System.Text;

namespace BlackoutButler.Core.Ups;

/// <summary>A byte-level serial channel. All calls happen on one thread.</summary>
public interface IUpsLink : IDisposable
{
    string Name { get; }
    bool IsOpen { get; }
    void Open();
    void Close();
    /// <summary>
    /// Sends <paramref name="command"/> (plus CR unless <paramref name="appendCr"/> is false) and returns the
    /// reply up to the terminator (CR or LF), without it; null on timeout.
    /// </summary>
    string? Query(string command, int timeoutMs, bool appendCr = true);
    /// <summary>Sends a command that produces no reply.</summary>
    void Send(string command, bool appendCr = true);
}

public sealed class PortBusyException(string port, Exception inner)
    : Exception($"{port} is in use by another program.", inner)
{
    public string Port { get; } = port;
}

public sealed class SerialUpsLink : IUpsLink
{
    readonly SerialPort _sp;

    public SerialUpsLink(string port, int baud = 2400, bool dtr = true)
    {
        _sp = new SerialPort(port, baud, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = dtr,       // many UPS cables draw power from DTR
            RtsEnable = false,
            ReadTimeout = 500,
            WriteTimeout = 1000,
            Encoding = Encoding.ASCII,
        };
    }

    public string Name => _sp.PortName;
    public bool IsOpen => _sp.IsOpen;

    public void Open()
    {
        try { _sp.Open(); }
        catch (UnauthorizedAccessException ex) { throw new PortBusyException(_sp.PortName, ex); }
        Thread.Sleep(250);
        try { _sp.DiscardInBuffer(); } catch { }
    }

    public void Close()
    {
        try { if (_sp.IsOpen) _sp.Close(); } catch { }
    }

    public void Send(string command, bool appendCr = true)
    {
        _sp.DiscardInBuffer();
        _sp.Write(appendCr ? command + "\r" : command);
    }

    public string? Query(string command, int timeoutMs, bool appendCr = true)
    {
        _sp.DiscardInBuffer();
        _sp.Write(appendCr ? command + "\r" : command);
        var sb = new StringBuilder(64);
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            while (_sp.BytesToRead > 0)
            {
                int b = _sp.ReadByte();
                if (b == '\r' || b == '\n')
                {
                    if (sb.Length == 0) continue;   // leading CR/LF of a CRLF pair
                    return sb.ToString();
                }
                if (b >= 0) sb.Append((char)b);
                if (sb.Length > 512) return sb.ToString();
            }
            Thread.Sleep(10);
        }
        return null;
    }

    public void Dispose()
    {
        Close();
        _sp.Dispose();
    }
}

/// <summary>An open USB HID device. Report buffers include the report-id byte at index 0.</summary>
public interface IHidChannel : IDisposable
{
    ushort VendorId { get; }
    ushort ProductId { get; }
    string Product { get; }
    string Path { get; }
    ushort UsagePage { get; }
    int InputLength { get; }
    int OutputLength { get; }
    int FeatureLength { get; }
    /// <summary>Report ids that appear in the device's input/feature descriptors.</summary>
    IReadOnlyList<byte> InputReportIds { get; }
    IReadOnlyList<byte> FeatureReportIds { get; }

    byte[]? GetFeature(byte reportId);
    byte[]? GetInputReport(byte reportId);
    /// <summary>Next input report from the interrupt pipe, or null after the timeout.</summary>
    byte[]? ReadInput(int timeoutMs);
    bool SetOutput(byte[] report);
    bool SetFeature(byte[] report);
}

public sealed record HidDeviceInfo(string Path, ushort VendorId, ushort ProductId, string Product, string Manufacturer, ushort UsagePage, ushort Usage)
{
    public string VidPid => $"{VendorId:X4}:{ProductId:X4}";
}

/// <summary>What Windows itself knows about the power supply (from GetSystemPowerStatus).</summary>
public sealed record WindowsPowerReading(bool? AcOnline, int? Percent, int? SecondsLeft, bool BatteryPresent, bool Low, bool Critical, bool Charging);
