using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using WifiOptimizer.Core;

namespace WifiOptimizer.Native;

public sealed class WlanException(int code) : Win32Exception(code)
{
    public bool LocationDenied => NativeErrorCode == 5;
}

/// <summary>
/// wlanapi.dll without parsing netsh text, which changes with the Windows language.
/// Passwords are never read: networks are joined through the profiles Windows already has.
/// </summary>
public sealed partial class Wlan : IDisposable
{
    private const int Connected = 1, CurrentConnection = 7, Infrastructure = 1, AnyBss = 3;
    private readonly nint _handle;
    private Guid _card;

    public Wlan()
    {
        Check(WlanOpenHandle(2, 0, out _, out _handle));
        try { _card = FindCard(); }
        catch { WlanCloseHandle(_handle, 0); throw; }
    }

    public Guid Card => _card;

    public void Dispose() => WlanCloseHandle(_handle, 0);

    private Guid FindCard()
    {
        Check(WlanEnumInterfaces(_handle, 0, out var list));
        try
        {
            var count = Marshal.ReadInt32(list);
            if (count == 0) throw new InvalidOperationException("Bu bilgisayarda Wi-Fi kartı bulunamadı.");
            Guid? first = null;
            for (var i = 0; i < count; i++)
            {
                var item = list + 8 + i * 532;
                var id = Marshal.PtrToStructure<Guid>(item);
                if (Marshal.ReadInt32(item, 528) == Connected) return id;
                first ??= id;
            }
            return first!.Value;
        }
        finally { WlanFreeMemory(list); }
    }

    /// <summary>null when not connected, also while switching.</summary>
    public Link? Current()
    {
        var code = WlanQueryInterface(_handle, in _card, CurrentConnection, 0, out _, out var p, 0);
        if (code == 5023) return null; // ERROR_INVALID_STATE: not connected
        Check(code);
        try
        {
            if (Marshal.ReadInt32(p) != Connected) return null;
            return new Link(
                Marshal.PtrToStringUni(p + 8)!, Ssid(p + 520), Mac(p + 560), Marshal.ReadInt32(p, 576),
                (uint)Marshal.ReadInt32(p, 580) / 1000.0, (uint)Marshal.ReadInt32(p, 584) / 1000.0);
        }
        finally { WlanFreeMemory(p); }
    }

    public void RequestScan()
    {
        var code = WlanScan(_handle, in _card, 0, 0, 0);
        if (code == 5) throw new WlanException(code); // any other failure still leaves the cached list
    }

    public IReadOnlyList<AccessPoint> List()
    {
        var profiles = SavedProfiles();
        Check(WlanGetNetworkBssList(_handle, in _card, 0, AnyBss, 0, 0, out var list));
        try
        {
            var total = Marshal.ReadInt32(list);
            var count = Marshal.ReadInt32(list, 4);
            var found = new Dictionary<string, AccessPoint>();
            for (var i = 0; i < count; i++)
            {
                var e = list + 8 + i * 360;
                var ssid = Ssid(e);
                if (Raw(e).All(x => x == 0)) continue; // hidden network
                int offset = Marshal.ReadInt32(e, 352), size = Marshal.ReadInt32(e, 356);
                var ies = Array.Empty<byte>();
                if (offset >= 0 && size > 0 && e - list + offset + size <= total)
                {
                    ies = new byte[size];
                    Marshal.Copy(e + offset, ies, 0, size);
                }
                var (stations, use) = Radio.BssLoad(ies);
                var mac = Mac(e + 40);
                found[mac] = new AccessPoint(
                    ssid, mac, Marshal.ReadInt32(e, 60), Marshal.ReadInt32(e, 56), Marshal.ReadInt32(e, 92) / 1000,
                    Marshal.ReadInt32(e, 52), stations, use, profiles.GetValueOrDefault(Convert.ToHexString(Raw(e)), []));
            }
            return [.. found.Values];
        }
        finally { WlanFreeMemory(list); }
    }

    /// <summary>Profile names by the exact bytes of the network name, because different bytes can look the same as text. One network can have several, for example "Ev" and "Ev 2".</summary>
    private Dictionary<string, List<string>> SavedProfiles()
    {
        Check(WlanGetAvailableNetworkList(_handle, in _card, 0, 0, out var list));
        try
        {
            var result = new Dictionary<string, List<string>>();
            for (var i = 0; i < Marshal.ReadInt32(list); i++)
            {
                var e = list + 8 + i * 628;
                var profile = Marshal.PtrToStringUni(e)!;
                if (profile.Length == 0) continue;
                var ssid = Convert.ToHexString(Raw(e + 512));
                if (!result.TryGetValue(ssid, out var names)) result[ssid] = names = [];
                if (names.Contains(profile)) continue;
                var inUse = (Marshal.ReadInt32(e, 620) & 1) != 0;
                names.Insert(inUse ? 0 : names.Count, profile);
            }
            return result;
        }
        finally { WlanFreeMemory(list); }
    }

    public void Connect(string profile, string? bssid)
    {
        var name = Marshal.StringToHGlobalUni(profile);
        var wanted = nint.Zero;
        try
        {
            if (bssid != null)
            {
                wanted = Marshal.AllocHGlobal(20);
                Marshal.Copy(new byte[20], 0, wanted, 20);
                Marshal.WriteByte(wanted, 0, 0x80);
                Marshal.WriteByte(wanted, 1, 1);
                Marshal.WriteInt16(wanted, 2, 20);
                Marshal.WriteInt32(wanted, 4, 1);
                Marshal.WriteInt32(wanted, 8, 1);
                Marshal.Copy(Convert.FromHexString(bssid.Replace(":", "")), 0, wanted + 12, 6);
            }
            var p = new ConnectionParameters { Profile = name, Bssids = wanted, BssType = Infrastructure };
            Check(WlanConnect(_handle, in _card, in p, 0));
        }
        finally
        {
            Marshal.FreeHGlobal(name);
            Marshal.FreeHGlobal(wanted);
        }
    }

    private static byte[] Raw(nint p)
    {
        var bytes = new byte[Math.Clamp(Marshal.ReadInt32(p), 0, 32)];
        Marshal.Copy(p + 4, bytes, 0, bytes.Length);
        return bytes;
    }

    private static string Ssid(nint p) => Radio.DisplayName(Encoding.UTF8.GetString(Raw(p)));

    private static string Mac(nint p)
    {
        var bytes = new byte[6];
        Marshal.Copy(p, bytes, 0, 6);
        return string.Join(':', bytes.Select(b => b.ToString("x2")));
    }

    private static void Check(int code)
    {
        if (code != 0) throw new WlanException(code);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ConnectionParameters
    {
        public int Mode;
        public nint Profile, Ssid, Bssids;
        public int BssType, Flags;
    }

    [LibraryImport("wlanapi.dll")] private static partial int WlanOpenHandle(int version, nint r, out int negotiated, out nint handle);
    [LibraryImport("wlanapi.dll")] private static partial int WlanCloseHandle(nint handle, nint r);
    [LibraryImport("wlanapi.dll")] private static partial void WlanFreeMemory(nint p);
    [LibraryImport("wlanapi.dll")] private static partial int WlanEnumInterfaces(nint handle, nint r, out nint list);
    [LibraryImport("wlanapi.dll")] private static partial int WlanQueryInterface(nint handle, in Guid card, int op, nint r, out int size, out nint data, nint type);
    [LibraryImport("wlanapi.dll")] private static partial int WlanScan(nint handle, in Guid card, nint ssid, nint ie, nint r);
    [LibraryImport("wlanapi.dll")] private static partial int WlanGetNetworkBssList(nint handle, in Guid card, nint ssid, int type, int secure, nint r, out nint list);
    [LibraryImport("wlanapi.dll")] private static partial int WlanGetAvailableNetworkList(nint handle, in Guid card, int flags, nint r, out nint list);
    [LibraryImport("wlanapi.dll")] private static partial int WlanConnect(nint handle, in Guid card, in ConnectionParameters p, nint r);
}
