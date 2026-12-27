using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace HangiAg.Native;

public sealed record TrafficReport(double Mbps, string? Program, int Pid)
{
    public bool Busy => Mbps >= HangiAg.Core.Measurement.BusyMbps;
}

/// <summary>
/// Finds out whether this computer itself is filling the line. My first measurements were all wrong
/// because Steam was downloading a game the whole time.
/// </summary>
public static partial class Traffic
{
    public static long ReceivedBytes(Guid card) =>
        NetworkInterface.GetAllNetworkInterfaces()
            .FirstOrDefault(n => Guid.TryParse(n.Id, out var id) && id == card)?.GetIPStatistics().BytesReceived ?? 0;

    public static async Task<TrafficReport> SampleAsync(Guid card, CancellationToken ct = default)
    {
        var before = await Task.Run(Activity, ct);
        var bytes = ReceivedBytes(card);
        var clock = Stopwatch.StartNew();
        await Task.Delay(2500, ct);
        var mbps = Math.Max(0, ReceivedBytes(card) - bytes) * 8 / 1e6 / clock.Elapsed.TotalSeconds;
        if (mbps < HangiAg.Core.Measurement.BusyMbps) return new TrafficReport(mbps, null, 0);

        // Windows shows bytes per program only to administrators. Among programs with open internet
        // connections, the one moving the most data right now is a good guess, and it is shown as one.
        var after = await Task.Run(Activity, ct);
        var top = after.Where(p => before.ContainsKey(p.Key))
            .Select(p => (Pid: p.Key, Moved: p.Value - before[p.Key]))
            .OrderByDescending(p => p.Moved).FirstOrDefault();
        var enough = top.Pid != 0 && top.Moved * 8 / 1e6 / clock.Elapsed.TotalSeconds >= mbps * 0.3;
        return enough ? new TrafficReport(mbps, NameOf(top.Pid), top.Pid) : new TrafficReport(mbps, null, 0);
    }

    /// <summary>Asks the program to close the way its own window would. Never kills it.</summary>
    public static bool AskToClose(int pid)
    {
        try
        {
            using var p = Process.GetProcessById(pid);
            if (p.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase) && p.MainModule?.FileName is { } exe)
            {
                using var _ = Process.Start(new ProcessStartInfo(exe) { ArgumentList = { "-shutdown" }, UseShellExecute = false });
                return true;
            }
            return p.CloseMainWindow();
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception)
        {
            return false;
        }
    }

    private static string NameOf(int pid)
    {
        using var p = Process.GetProcessById(pid);
        if (p.ProcessName.Equals("steam", StringComparison.OrdinalIgnoreCase)) return "Steam";
        try
        {
            var text = p.MainModule?.FileVersionInfo.FileDescription;
            if (!string.IsNullOrWhiteSpace(text)) return text.Trim();
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException) { }
        return p.ProcessName;
    }

    private static Dictionary<int, ulong> Activity()
    {
        var result = new Dictionary<int, ulong>();
        foreach (var pid in Connected())
        {
            if (pid == Environment.ProcessId) continue;
            var h = OpenProcess(0x1000, 0, pid); // PROCESS_QUERY_LIMITED_INFORMATION
            if (h == 0) continue;
            if (GetProcessIoCounters(h, out var io) != 0) result[pid] = io.ReadBytes + io.WriteBytes + io.OtherBytes;
            CloseHandle(h);
        }
        return result;
    }

    /// <summary>Programs with an established TCP connection that leaves this computer.</summary>
    private static HashSet<int> Connected()
    {
        var pids = new HashSet<int>();
        foreach (var (family, size, state, remote, pid) in new[] { (2, 24, 0, 12, 20), (23, 56, 48, 24, 52) })
        {
            var length = 0;
            _ = GetExtendedTcpTable(0, ref length, 0, family, 4, 0);
            length += 4096; // the table can grow between the two calls
            var table = Marshal.AllocHGlobal(length);
            try
            {
                if (GetExtendedTcpTable(table, ref length, 0, family, 4, 0) != 0) continue;
                for (var i = 0; i < Marshal.ReadInt32(table); i++)
                {
                    var row = table + 4 + i * size;
                    var local = family == 2 ? Marshal.ReadByte(row, remote) == 127
                        : Marshal.ReadInt64(row, remote) == 0 && Marshal.ReadInt64(row, remote + 8) == 1L << 56;
                    if (Marshal.ReadInt32(row, state) == 5 && !local) pids.Add(Marshal.ReadInt32(row, pid));
                }
            }
            finally { Marshal.FreeHGlobal(table); }
        }
        return pids;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong Reads, Writes, Others, ReadBytes, WriteBytes, OtherBytes;
    }

    [LibraryImport("iphlpapi.dll")] private static partial int GetExtendedTcpTable(nint table, ref int size, int sort, int family, int kind, int r);
    [LibraryImport("kernel32.dll")] private static partial nint OpenProcess(int access, int inherit, int pid);
    [LibraryImport("kernel32.dll")] private static partial int GetProcessIoCounters(nint process, out IoCounters counters);
    [LibraryImport("kernel32.dll")] private static partial int CloseHandle(nint handle);
}
