using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using WifiOptimizer.Core;
using Microsoft.Win32;

namespace WifiOptimizer.Native;

/// <summary>
/// The few Wi-Fi card settings this app may touch. Reading needs no rights. Writing happens in a second,
/// elevated copy of this program that accepts nothing but the keywords below.
/// </summary>
public static class CardSettings
{
    private const string ClassKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e972-e325-11ce-bfc1-08002be10318}";

    // Names as MediaTek drivers use them. Other cards simply offer nothing to try.
    private static readonly (string Keyword, string Value, string Label, bool Only24)[] Known =
    [
        ("RoamIndicateTh", "1", "Kart boşuna başka ağ aramasın", false),
        ("BWSelection24G", "1", "2,4 GHz'te dar ve daha sakin kanal", true),
        ("LowPowerEnable", "0", "Wi-Fi güç tasarrufu kapalı", false),
        ("UAPSDSupport", "0", "Paket biriktirme kapalı", false),
    ];

    public static IReadOnlyList<Tweak> Options(Guid card, AccessPoint ap)
    {
        using var key = Find(card);
        if (key is null) return [];
        return [.. Known.Where(k => !k.Only24 || ap.FreqMhz < 4900)
            .Select(k => (k, now: key.GetValue(k.Keyword) as string))
            .Where(x => x.now is not null && x.now != x.k.Value && Valid(key, x.k.Keyword, x.k.Value)
                && Valid(key, x.k.Keyword, x.now)) // what cannot be put back is not touched
            .Select(x => new Tweak(x.k.Keyword, x.now!, x.k.Value, x.k.Label))];
    }

    /// <summary>Known keyword, and a value the driver itself lists for it.</summary>
    public static bool Allowed(Guid card, string keyword, string value)
    {
        if (Known.All(k => k.Keyword != keyword)) return false;
        using var key = Find(card);
        return key is not null && Valid(key, keyword, value);
    }

    private static bool Valid(RegistryKey card, string keyword, string value)
    {
        if (value.Length != 1 || !char.IsAsciiDigit(value[0])) return false;
        using var choices = card.OpenSubKey($@"Ndi\Params\{keyword}\Enum");
        return choices?.GetValueNames().Contains(value) == true;
    }

    private static RegistryKey? Find(Guid card)
    {
        using var root = Registry.LocalMachine.OpenSubKey(ClassKey);
        foreach (var name in root?.GetSubKeyNames() ?? [])
        {
            if (name.Length != 4 || !name.All(char.IsAsciiDigit)) continue;
            var key = root!.OpenSubKey(name);
            if (Guid.TryParse(key?.GetValue("NetCfgInstanceId") as string, out var id) && id == card) return key;
            key?.Dispose();
        }
        return null;
    }

    /// <summary>Runs elevated. The adapter name never reaches the command line, only a GUID, a known word and a digit.</summary>
    public static bool Write(Guid card, string keyword, string value)
    {
        if (!Allowed(card, keyword, value)) return false;
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        var home = Path.Combine(system, "WindowsPowerShell", "v1.0");
        var start = new ProcessStartInfo(Path.Combine(home, "powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = system,
            ArgumentList =
            {
                "-NoProfile", "-NonInteractive", "-Command",
                "$ErrorActionPreference='Stop'; $n=(Get-NetAdapter | Where-Object InterfaceGuid -eq '" + card.ToString("B") + "').Name; "
                + "Set-NetAdapterAdvancedProperty -Name ([WildcardPattern]::Escape($n)) -RegistryKeyword '" + keyword + "' -RegistryValue '" + value + "'",
            },
        };
        // The user's own environment could point an elevated PowerShell at other modules.
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        start.Environment.Clear();
        start.Environment["SystemRoot"] = start.Environment["windir"] = windows;
        start.Environment["PATH"] = system;
        start.Environment["PSModulePath"] = Path.Combine(home, "Modules");
        start.Environment["TEMP"] = start.Environment["TMP"] = Path.Combine(windows, "Temp");
        using var p = Process.Start(start)!;
        if (!p.WaitForExit(30000))
        {
            p.Kill();
            return false;
        }
        return p.ExitCode == 0;
    }
}

/// <summary>The window's side: starts the elevated copy once, so Windows asks only one time.</summary>
public sealed partial class ElevatedTuner(Guid card, WindowsWifi wifi) : ITuner, IDisposable
{
    public const string Argument = "--kart-ayari";
    private NamedPipeServerStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;
    private bool _lost;

    public Guid Card => card;

    public IReadOnlyList<Tweak> Options(AccessPoint ap) => CardSettings.Options(card, ap);

    /// <summary>False when the user said no to the Windows question.</summary>
    public async Task<bool> StartAsync(CancellationToken ct)
    {
        var name = "WifiOptimizer-" + Guid.NewGuid().ToString("N");
        var rights = new PipeSecurity();
        rights.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.FullControl, AccessControlType.Allow));
        _pipe = NamedPipeServerStreamAcl.Create(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, rights);
        Process helper;
        try
        {
            helper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = true, Verb = "runas", Arguments = $"{Argument} {name} {card:D}",
            })!;
        }
        catch (Win32Exception e) when (e.NativeErrorCode == 1223)
        {
            return false;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(20));
        await _pipe.WaitForConnectionAsync(limit.Token);
        if (!GetNamedPipeClientProcessId(_pipe.SafePipeHandle, out var id) || id != helper.Id)
            throw new InvalidOperationException("Yönetici yardımcısına bağlanılamadı.");
        _reader = new StreamReader(_pipe);
        _writer = new StreamWriter(_pipe) { AutoFlush = true };
        return true;
    }

    public async Task ApplyAsync(string keyword, string value)
    {
        if (_writer is null || _reader is null) throw new InvalidOperationException("Yönetici izni alınmadı.");
        if (_lost) throw new InvalidOperationException("Yönetici yardımcısı yanıt vermiyor.");
        _lost = true; // stays so on a timeout, otherwise a late answer would be read as the next one's
        await _writer.WriteLineAsync($"{keyword} {value}");
        var answer = await _reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(45));
        _lost = answer is null;
        if (answer != "ok") throw new InvalidOperationException("Windows bu kart ayarını değiştirmedi.");
        await wifi.WaitForCardAsync(TimeSpan.FromSeconds(20));
    }

    public void Dispose() => _pipe?.Dispose();

    /// <summary>The elevated side. Ends as soon as the window goes away.</summary>
    public static void Serve(string pipe, string card)
    {
        if (!Guid.TryParse(card, out var id)) return;
        using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.None, TokenImpersonationLevel.Identification);
        client.Connect(10000);
        using var reader = new StreamReader(client);
        using var writer = new StreamWriter(client) { AutoFlush = true };
        while (reader.ReadLine() is { } line)
        {
            var parts = line.Split(' ');
            writer.WriteLine(parts.Length == 2 && CardSettings.Write(id, parts[0], parts[1]) ? "ok" : "no");
        }
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out int id);
}
