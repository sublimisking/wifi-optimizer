using System.IO;
using System.Text.Json;
using HangiAg.Core;

namespace HangiAg;

public sealed class Settings
{
    public Usage Usage { get; set; } = Usage.Game;
    /// <summary>Radios the user unticked.</summary>
    public HashSet<string> Skipped { get; set; } = [];
    /// <summary>Card settings as they were before this app changed them.</summary>
    public Dictionary<string, string> Undo { get; set; } = [];
}

/// <summary>Settings, history and log. All of it stays in this folder on this computer.</summary>
public static class Store
{
    public static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HangiAg");

    private static string PathOf(string name) => Path.Combine(Folder, name);

    public static Settings LoadSettings()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(PathOf("ayarlar.json"))) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public static void Save(Settings s) => Try(() => File.WriteAllText(PathOf("ayarlar.json"), JsonSerializer.Serialize(s)));

    public static void AddHistory(Measurement m) =>
        Try(() => File.AppendAllText(PathOf("gecmis.jsonl"), JsonSerializer.Serialize(m) + "\n"));

    public static List<Measurement> LoadHistory()
    {
        var all = new List<Measurement>();
        try
        {
            foreach (var line in File.ReadLines(PathOf("gecmis.jsonl")))
                try { if (JsonSerializer.Deserialize<Measurement>(line) is { } m) all.Add(m); }
                catch (JsonException) { } // a half written line must not hide the rest
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        return all;
    }

    public static void Log(string text) =>
        Try(() => File.AppendAllText(PathOf("gunluk.txt"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {text}\n"));

    private static void Try(Action write)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            write();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
