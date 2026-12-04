using System.Buffers.Binary;
using System.ComponentModel;
using System.Runtime.InteropServices;
using HidSharp;
using Microsoft.Win32.SafeHandles;

namespace BatteryMonitor;

internal sealed class RazerBarracudaProvider : IBatteryProvider
{
    private const uint GenericRead = 0x80000000;
    private const uint ShareReadWrite = 3;
    private const uint OpenExisting = 3;

    public string Name => "Razer Barracuda X (2022)";
    public DeviceKind Kind => DeviceKind.Headset;
    public string PluginProtocol => "razer-barracuda-x-2022";
    public bool MatchesReceiver(int vendor, int product) => vendor == 0x1532 && product == 0x0550;

    public BatteryReading? Read(IReadOnlyList<HidDevice> devices, Action<string>? trace)
    {
        foreach (var device in devices)
        {
            if (!MatchesReceiver(device.VendorID, device.ProductID) ||
                device.GetMaxInputReportLength() != 64 || device.GetMaxOutputReportLength() != 64 ||
                !HidReports.HasUsage(device, 0xFF000001)) continue;
            using var stream = HidReports.Open(device);
            using var control = CreateFile(device.DevicePath, GenericRead, ShareReadWrite, 0, OpenExisting, 0, 0);
            if (control.IsInvalid) throw new IOException("Cannot open HID control handle.", new Win32Exception());

            byte sequence = 0;
            byte[]? Query(byte group, byte[] command, Func<byte[], bool> matches)
            {
                sequence = (byte)(sequence % 127 + 1);
                var output = new byte[64];
                output[0] = 2;
                output[1] = 0x80;
                output[2] = (byte)(4 + command.Length);
                output[5] = 0x50;
                output[6] = 0x41;
                output[7] = group;
                output[8] = sequence;
                command.CopyTo(output, 9);
                BinaryPrimitives.WriteUInt16LittleEndian(output.AsSpan(3), Checksum(output));

                for (int attempt = 0; attempt < 5; attempt++)
                {
                    if (attempt > 0) Thread.Sleep(50);
                    trace?.Invoke($"> {Convert.ToHexString(output.AsSpan(0, 9 + command.Length))}");
                    stream.Write(output);
                    var ack = new byte[64];
                    ack[0] = 2;
                    if (!HidD_GetInputReport(control, ack, ack.Length))
                        throw new IOException("Cannot read the YS-Tech acknowledgement.", new Win32Exception());
                    trace?.Invoke($"? {Convert.ToHexString(ack.AsSpan(0, 2))}");
                    if (ack[1] == 'F') continue;
                    if (ack[1] != 'O') return null;

                    byte[]? response = null;
                    HidReports.Read(stream, 64, report =>
                    {
                        response = FindResponse(report, matches);
                        return response is not null;
                    }, trace);
                    return response;
                }
                return null;
            }

            byte[]? RemoteMode(byte mode) => Query(0x0E, [2, 0xE1, mode],
                data => data.Length >= 13 && data[10] == 0x0E && data[11] == (sequence | 0x80));
            byte? Get(byte command) => Query(0x08, [3, command, 0, 0],
                data => data.Length >= 14 && data[2] == 8 && data[10] == command &&
                    data[11] == 1 && data[12] >= 1 && data.Length >= 13 + data[12])?[13];

            try
            {
                var remote = RemoteMode(1);
                if (remote is null || remote[12] != 0) continue;
                var level = Get(0x21);
                if (level is null or > 100) continue;
                bool? charging = null;
                try { charging = Get(0x2A) switch { 0 => false, 1 => true, _ => null }; }
                catch (Exception ex) when (ex is IOException or TimeoutException)
                {
                    trace?.Invoke(ex.Message);
                }
                return new(level.Value, charging);
            }
            finally
            {
                // Undo the temporary routing used for this status exchange.
                try { RemoteMode(0); }
                catch (Exception ex) when (ex is IOException or TimeoutException)
                {
                    trace?.Invoke(ex.Message);
                }
            }
        }
        return null;
    }

    private static byte[]? FindResponse(byte[] report, Func<byte[], bool> matches)
    {
        if (report.Length < 2 || report[0] != 2 || report[1] > report.Length - 2) return null;
        int end = 2 + report[1];
        for (int start = 2; start + 10 <= end;)
        {
            if (report[start] != 0x50 || report[start + 1] != 0x49) return null;
            int size = 10 + BinaryPrimitives.ReadUInt16LittleEndian(report.AsSpan(start + 8));
            if (size > end - start) return null;
            var frame = report[start..(start + size)];
            if (matches(frame)) return frame;
            start += size;
        }
        return null;
    }

    private static ushort Checksum(byte[] report)
    {
        int crc = 0;
        foreach (byte value in report)
        {
            crc ^= value << 8;
            for (int bit = 0; bit < 8; bit++)
                crc = ((crc << 1) ^ ((crc & 0x8000) == 0 ? 0 : 0x1021)) & 0xFFFF;
        }
        return (ushort)crc;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share,
        nint security, uint disposition, uint flags, nint template);

    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetInputReport(SafeFileHandle device, [In, Out] byte[] report, int size);
}
