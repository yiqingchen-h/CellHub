using System.Runtime.InteropServices;
using Windows.Devices.Enumeration;

namespace CellHub.Infrastructure.Hardware;

// Windows 容器标识跨接口去重，无法识别时回退到原有分组逻辑。
internal static class DeviceContainer
{
    public const string Property = "System.Devices.ContainerId";
    public static string? FromInfo(DeviceInformation info) =>
        info.Properties.TryGetValue(Property, out var value) && value is Guid id && id != Guid.Empty ? id.ToString("N") : null;

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey { public Guid Format; public uint Index; }

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(uint node, ref PropertyKey key, out uint type, out Guid data, ref uint length, uint flags);

    public static string? FromHid(string path)
    {
        var parts = path.Split('#');
        if (parts.Length < 4) return null;
        var instance = $@"HID\{parts[1]}\{parts[2]}";
        if (CM_Locate_DevNodeW(out var node, instance, 0) != 0) return null;
        return FromNode(node);
    }

    public static string? FromNode(uint node)
    {
        var key = new PropertyKey { Format = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), Index = 2 };
        uint size = 16;
        return CM_Get_DevNode_PropertyW(node, ref key, out _, out var id, ref size, 0) == 0 && id != Guid.Empty
            ? id.ToString("N") : null;
    }
}
