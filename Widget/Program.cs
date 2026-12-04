using System.Runtime.InteropServices;
using Microsoft.Windows.Widgets.Providers;
using WinRT;

namespace BatteryMonitor.Widgets;

internal static class Program
{
    internal static readonly Guid ClassId = new("3D94D19B-2096-4861-8C7B-DD599271767E");

    [MTAThread]
    private static void Main(string[] args)
    {
        if (!args.Any(arg => arg.Equals("-Embedding", StringComparison.OrdinalIgnoreCase))) return;

        int initialized = CoInitializeEx(0, 0);
        Marshal.ThrowExceptionForHR(initialized);
        try
        {
            ComWrappersSupport.InitializeComWrappers();
            using var provider = new BatteryWidgetProvider();
            var factory = new WidgetClassFactory(provider);
            var classId = ClassId;
            Marshal.ThrowExceptionForHR(CoRegisterClassObject(in classId, factory, 4, 1, out uint cookie));
            try { provider.WaitUntilRemoved(); }
            finally
            {
                CoRevokeClassObject(cookie);
                GC.KeepAlive(factory);
            }
        }
        finally { CoUninitialize(); }
    }

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(nint reserved, uint flags);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    [DllImport("ole32.dll")]
    private static extern int CoRegisterClassObject(in Guid clsid,
        [MarshalAs(UnmanagedType.IUnknown)] object factory, uint context, uint flags, out uint cookie);

    [DllImport("ole32.dll")]
    private static extern int CoRevokeClassObject(uint cookie);
}

[ComImport, Guid("00000001-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IClassFactory
{
    [PreserveSig]
    int CreateInstance(nint outer, ref Guid IID, out nint instance);

    [PreserveSig]
    int LockServer([MarshalAs(UnmanagedType.Bool)] bool locked);
}

[ComVisible(true), ClassInterface(ClassInterfaceType.None)]
internal sealed class WidgetClassFactory(IWidgetProvider provider) : IClassFactory
{
    public int CreateInstance(nint outer, ref Guid iid, out nint instance)
    {
        instance = 0;
        if (outer != 0) return unchecked((int)0x80040110);

        nint inspectable = 0;
        try
        {
            inspectable = MarshalInspectable<IWidgetProvider>.FromManaged(provider);
            return Marshal.QueryInterface(inspectable, in iid, out instance);
        }
        catch (Exception ex) { return Marshal.GetHRForException(ex); }
        finally { if (inspectable != 0) Marshal.Release(inspectable); }
    }

    public int LockServer(bool locked) => 0;
}
