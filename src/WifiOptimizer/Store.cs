using System.IO;
using System.Text.Json;
using WifiOptimizer.Core;

namespace WifiOptimizer;

public sealed class Settings
{
    public Usage Usage { get; set; } = Usage.Game;
    /// <summary>Radios the user unticked.</summary>
    public HashSet<string> Skipped { get; set; } = [];
}

/// <summary>Settings, history and log. All of it stays in this folder on this computer.</summary>
public static class Store
{
    public static readonly string Folder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WifiOptimizer");

    private static string PathOf(string name) => Path.Combine(Folder, name);

    public static Settings LoadSettings()
    {
        try { return JsonSerializer.Deserialize<Settings>(File.ReadAllText(PathOf("ayarlar.json"))) ?? new(); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return new(); }
    }

    public static void Save(Settings s) => Try(() => File.WriteAllText(PathOf("ayarlar.json"), JsonSerializer.Serialize(s)));

    /// <summary>
    /// Original settings of every card this app changed. Throws when the file exists but cannot be read,
    /// because "nothing to undo" would then be a lie.
    /// </summary>
    public static Dictionary<Guid, Dictionary<string, string>> LoadUndo() =>
        File.Exists(PathOf(UndoFile))
            ? JsonSerializer.Deserialize<Dictionary<Guid, Dictionary<string, string>>>(File.ReadAllText(PathOf(UndoFile))) ?? []
            : [];

    /// <summary>Throws when it cannot be written: no card setting may change without a way back on disk.</summary>
    public static void SaveUndo(Dictionary<Guid, Dictionary<string, string>> undo)
    {
        Directory.CreateDirectory(Folder);
        var draft = PathOf(UndoFile) + ".yeni";
        using (var file = new FileStream(draft, FileMode.Create))
        {
            JsonSerializer.Serialize(file, undo);
            file.Flush(flushToDisk: true);
        }
        File.Move(draft, PathOf(UndoFile), overwrite: true);
    }

    /// <summary>The same two, for the session.</summary>
    public sealed class UndoRecord : IUndoStore
    {
        public Dictionary<Guid, Dictionary<string, string>> Load() => LoadUndo();
        public void Save(Dictionary<Guid, Dictionary<string, string>> originals) => SaveUndo(originals);
    }

    private const string UndoFile = "kart-eski-hali.json";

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
