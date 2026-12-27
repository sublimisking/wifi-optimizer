using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace WifiOptimizer.Native;

public sealed record TrafficReport(double Mbps, string? Program, int Pid, DateTime Started = default)
{
    public bool Busy => Mbps >= WifiOptimizer.Core.Measurement.BusyMbps;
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
        if (mbps < WifiOptimizer.Core.Measurement.BusyMbps) return new TrafficReport(mbps, null, 0);

        // Windows shows bytes per program only to administrators. Among programs with open internet
        // connections, the one moving the most data outside of files is a good guess, and it is shown as one.
        // Socket traffic counts as "other" I/O: Steam showed 18.6 Mbit/s there while the card received 20.2.
        var after = await Task.Run(Activity, ct);
        var top = after.Where(p => before.ContainsKey(p.Key))
            .Select(p => (Pid: p.Key, Moved: p.Value - before[p.Key]))
            .OrderByDescending(p => p.Moved).FirstOrDefault();
        var enough = top.Pid != 0 && top.Moved * 8 / 1e6 / clock.Elapsed.TotalSeconds >= mbps * 0.3;
        try
        {
            if (enough) return new TrafficReport(mbps, NameOf(top.Pid), top.Pid, StartOf(top.Pid));
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { } // it just ended
        return new TrafficReport(mbps, null, 0);
    }

    /// <summary>Asks the program to close the way its own window would. Never kills it.</summary>
    public static bool AskToClose(TrafficReport report)
    {
        try
        {
            using var p = Process.GetProcessById(report.Pid);
            if (p.StartTime != report.Started) return false; // the number now belongs to another program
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

    private static DateTime StartOf(int pid)
    {
        using var p = Process.GetProcessById(pid);
        return p.StartTime;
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
            if (GetProcessIoCounters(h, out var io) != 0) result[pid] = io.OtherBytes;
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
