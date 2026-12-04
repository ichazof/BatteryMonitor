using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace BatteryMonitor;

internal sealed record PnpBluetoothDevice(string Address, Guid? Container, string Name, bool Le,
    bool Connected, BatteryReading? Reading);

internal static partial class PnpInventory
{
    private const uint Success = 0;
    private const uint BufferSmall = 0x1A;
    private const uint FilterEnumerator = 1;
    private const uint FilterPresent = 0x100;
    private const uint Started = 0x00000008;
    private const uint DeviceDisconnected = 0x02000000;
    private static readonly PropertyKey Container = new("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c", 2);
    private static readonly PropertyKey Name = new("b725f130-47ef-101a-a5f1-02608c9eebac", 10);
    private static readonly PropertyKey BusName = new("540b947e-8b40-45bc-a8a2-6a0b894cbda2", 4);
    private static readonly PropertyKey Connected = new("78c34fc8-104a-4aca-9ea4-524d52996e57", 55);
    private static readonly PropertyKey Battery = new("104ea319-6ee2-4701-bd47-8ddbf425bbe5", 2);

    public static UsbDevice[] ListUsb()
    {
        var devices = new List<UsbDevice>();
        foreach (string id in List("USB"))
        {
            var match = UsbId().Match(id);
            if (!match.Success || CM_Locate_DevNodeW(out uint node, id, 0) != Success) continue;
            devices.Add(new(id, ReadString(node, BusName) ?? ReadString(node, Name) ?? match.Value.TrimEnd('\\'),
                Convert.ToUInt16(match.Groups[1].Value, 16), Convert.ToUInt16(match.Groups[2].Value, 16),
                ReadContainer(node)));
        }
        return devices.ToArray();
    }

    public static PnpBluetoothDevice[] ListBluetooth()
    {
        var nodes = new List<(string? Address, Guid? Container, string? Name, bool Le, bool Connected, BatteryReading? Reading)>();
        foreach (string enumerator in new[] { "BTHLE", "BTHENUM" })
        {
            foreach (string id in List(enumerator))
            {
                if (CM_Locate_DevNodeW(out uint node, id, 0) != Success) continue;
                var match = DeviceAddress().Match(id);
                bool main = match.Success;
                Guid? container = ReadContainer(node);
                if (!main && container is null) continue;
                byte? battery = ReadByte(node, Battery, 0x03); // DEVPROP_TYPE_BYTE
                bool connected = ReadByte(node, Connected, 0x11) is byte flag ? flag != 0 :
                    CM_Get_DevNode_Status(out uint state, out _, node, 0) == Success &&
                    (state & (Started | DeviceDisconnected)) == Started;
                nodes.Add((main ? match.Groups[1].Value.ToLowerInvariant() : null, container,
                    main ? ReadString(node, Name) : null, enumerator == "BTHLE", connected,
                    battery is <= 100 ? new(battery.Value, null) : null));
            }
        }

        return nodes.Where(node => node.Address is not null).GroupBy(node => node.Address!)
            .Select(group =>
            {
                Guid? container = group.Select(node => node.Container).FirstOrDefault(id => id is not null);
                bool connected = group.Any(node => node.Connected);
                var readings = nodes.Where(node => node.Connected && node.Reading is not null &&
                        (node.Address == group.Key || container is not null && node.Container == container))
                    .Select(node => node.Reading).Distinct().ToArray();
                return new PnpBluetoothDevice(group.Key, container, group.Select(node => node.Name)
                    .FirstOrDefault(name => !string.IsNullOrWhiteSpace(name)) ?? "Bluetooth",
                    group.Any(node => node.Le), connected, readings.Length == 1 ? readings[0] : null);
            }).ToArray();
    }

    public static Guid? GetHidContainer(string interfacePath)
    {
        var parts = interfacePath.Split('#');
        if (parts.Length < 4 || !parts[0].Equals(@"\\?\hid", StringComparison.OrdinalIgnoreCase)) return null;
        string instance = $@"HID\{parts[1]}\{parts[2]}";
        return CM_Locate_DevNodeW(out uint node, instance, 0) == Success ? ReadContainer(node) : null;
    }

    private static string[] List(string enumerator)
    {
        const uint flags = FilterEnumerator | FilterPresent;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint result = CM_Get_Device_ID_List_SizeW(out uint size, enumerator, flags);
            if (result != Success)
                throw new IOException($"Windows PnP {enumerator}: CONFIGRET 0x{result:X}");
            if (size <= 1) return [];
            var buffer = new char[size];
            result = CM_Get_Device_ID_ListW(enumerator, buffer, size, flags);
            if (result == Success) return new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries);
            if (result != BufferSmall) throw new IOException($"Windows PnP {enumerator}: CONFIGRET 0x{result:X}");
        }
        throw new IOException($"Список Windows PnP ({enumerator}) изменился во время сканирования.");
    }

    private static Guid? ReadContainer(uint node)
    {
        var data = new byte[16];
        uint size = (uint)data.Length;
        if (CM_Get_DevNode_PropertyW(node, in Container, out uint type, data, ref size, 0) != Success ||
            type != 0x0D || size != 16) return null; // DEVPROP_TYPE_GUID
        var value = new Guid(data);
        return value == Guid.Empty ? null : value;
    }

    private static byte? ReadByte(uint node, PropertyKey key, uint expectedType)
    {
        var data = new byte[1];
        uint size = 1;
        return CM_Get_DevNode_PropertyW(node, in key, out uint type, data, ref size, 0) == Success &&
            type == expectedType && size == 1 ? data[0] : null;
    }

    private static string? ReadString(uint node, PropertyKey key)
    {
        var data = new byte[1024];
        uint size = (uint)data.Length;
        if (CM_Get_DevNode_PropertyW(node, in key, out uint type, data, ref size, 0) != Success ||
            type != 0x12 || size < 2) return null; // DEVPROP_TYPE_STRING
        var text = Encoding.Unicode.GetString(data, 0, (int)size).TrimEnd('\0');
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(string format, uint number)
    {
        private readonly Guid formatId = new(format);
        private readonly uint propertyId = number;
    }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint length, string filter, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Get_Device_ID_ListW(string filter, [Out] char[] buffer, uint length, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint CM_Locate_DevNodeW(out uint node, string instanceId, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_Status(out uint status, out uint problem, uint node, uint flags);

    [DllImport("cfgmgr32.dll", ExactSpelling = true)]
    private static extern uint CM_Get_DevNode_PropertyW(uint node, in PropertyKey key, out uint type,
        [Out] byte[] buffer, ref uint length, uint flags);

    [GeneratedRegex(@"^USB\\VID_([0-9A-F]{4})&PID_([0-9A-F]{4})\\", RegexOptions.IgnoreCase)]
    private static partial Regex UsbId();

    [GeneratedRegex(@"^BTH(?:LE|ENUM)\\DEV_([0-9A-F]{12})\\", RegexOptions.IgnoreCase)]
    private static partial Regex DeviceAddress();
}
