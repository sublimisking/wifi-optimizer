using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using HangiAg.Core;
using HangiAg.Native;

namespace HangiAg;

public sealed record RowView(string Bssid, string Name, string Mark, bool Included, string GradeText, Brush GradeFg, string Numbers, string Air)
{
    public string Spoken => $"{Name} {Mark}, {GradeText}, {Numbers}, {Air}";
    public string IncludeName => $"{Name} ölçülsün";
}

public sealed record Card(string Title, string Value, string Hint);

public partial class MainWindow : Window
{
    private enum BusyChoice { Clear, Ignore, Cancel }

    private readonly Settings _settings = Store.LoadSettings();
    private readonly List<Measurement> _history = Store.LoadHistory();
    private readonly Dictionary<string, Measurement> _results = [];
    private Dictionary<Guid, Dictionary<string, string>>? _undo = [];
    private Wlan? _wlan;
    private WindowsWifi? _wifi;
    private IReadOnlyList<AccessPoint> _all = [];
    private IReadOnlyList<string> _trials = [];
    private Link? _current;
    private string? _selected;
    private CancellationTokenSource? _run;
    private TaskCompletionSource<BusyChoice>? _busyAnswer;
    private TrafficReport? _traffic;
    private bool _busy, _rendering, _closeWhenDone, _undoing;

    public MainWindow()
    {
        InitializeComponent();
        SourceInitialized += (_, _) =>
        {
            var dark = Palette.Light ? 0 : 1;
            _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 20, ref dark, 4);
        };
        foreach (RadioButton b in UsagePanel.Children) b.IsChecked = (string)b.Tag == _settings.Usage.ToString();
        try { _undo = Store.LoadUndo(); }
        catch (Exception e)
        {
            _undo = null;
            Store.Log("Eski kart ayarları okunamadı: " + e.Message);
        }
        Loaded += async (_, _) => await OpenAsync();
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(nint window, int attribute, ref int value, int size);

    private IEnumerable<AccessPoint> Mine => _all.Where(a => a.Saved);
    private Measurement? Best => Scoring.Best(_settings.Usage, _results.Values);

    private static string UsageName(Usage u) => u switch
    {
        Usage.Game => "Oyun", Usage.Download => "Oyun indirme", Usage.Video => "Film ve YouTube", _ => "Genel kullanım",
    };

    // -- Finding networks ---------------------------------------------------------

    /// <summary>Shows what Windows already knows at once, then refreshes it with a real scan.</summary>
    private async Task OpenAsync()
    {
        try
        {
            _wlan = new Wlan();
            _wifi = new WindowsWifi(_wlan);
            Show(_wifi.Known());
        }
        catch (Exception e)
        {
            Problem(e);
            Render();
            return;
        }
        await ScanAsync(quiet: true);
    }

    private void Show(IReadOnlyList<AccessPoint> found)
    {
        _all = found;
        ReadCurrent();
        if (_selected is null || Mine.All(a => a.Bssid != _selected))
            _selected = _current?.Bssid is { } b && Mine.Any(a => a.Bssid == b) ? b : Mine.MaxBy(Radio.Estimate)?.Bssid;
        Summary();
        Render();
    }

    private async Task ScanAsync(bool quiet)
    {
        if (_busy) return;
        if (_wifi is null)
        {
            await OpenAsync();
            return;
        }
        if (!quiet) SetBusy(true);
        ScanButton.Content = "Taranıyor";
        try
        {
            var found = await _wifi.ScanAsync();
            await Task.Delay(1000); // the link speed reads far too high right after a scan
            if (_run is null) Show(found); // a measurement may have started meanwhile, it keeps its own list
        }
        catch (Exception e)
        {
            Problem(e);
        }
        ScanButton.Content = "Yeniden tara";
        if (!quiet) SetBusy(false);
    }

    private async void OnScan(object sender, RoutedEventArgs e) => await ScanAsync(quiet: false);

    // -- Measuring and optimizing ---------------------------------------------------

    private async void OnMeasure(object sender, RoutedEventArgs e) => await RunAsync(optimize: false);
    private async void OnOptimize(object sender, RoutedEventArgs e) => await RunAsync(optimize: true);

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _busyAnswer?.TrySetResult(BusyChoice.Cancel);
        _run?.Cancel();
        StopButton.IsEnabled = false;
        Status("Durduruluyor", "Başladığın ağa ve ayarlara dönülüyor.");
    }

    private async Task RunAsync(bool optimize)
    {
        if (_busy || _wifi is null || _wlan is null) return;
        var chosen = Mine.Where(a => !_settings.Skipped.Contains(a.Bssid)).ToList();
        if (chosen.Count == 0)
        {
            Status("Ölçülecek ağ yok", "Listeden en az bir ağın kutusunu işaretle.");
            return;
        }

        SetBusy(true);
        using var run = _run = new CancellationTokenSource();
        Link? origin = null;
        TestRunner? runner = null;
        StopButton.IsEnabled = true;
        StopButton.Visibility = Visibility.Visible;
        MeasureButton.Visibility = OptimizeButton.Visibility = Visibility.Collapsed;
        try
        {
            origin = _wifi.Current();
            if (await QuietLineAsync(run.Token) == BusyChoice.Cancel) throw new OperationCanceledException();
            _results.Clear();
            _trials = [];
            Progress.Visibility = Visibility.Visible;
            Progress.Maximum = chosen.Count;
            Progress.Value = 0;

            var title = "Ölçülüyor";
            var step = new Progress<string>(s => { if (_run is { IsCancellationRequested: false }) Status(title, s); });
            runner = new TestRunner(_wifi, new Meter(_wifi, r => new WindowsPinger(r), WifiHttp.Create));
            runner.Started += (ap, i, n) => Dispatcher.Invoke(() =>
            {
                title = $"{i}/{n} ölçülüyor: {ap.Name}";
                _selected = ap.Bssid;
                Progress.Value = i - 0.5;
                Render();
            });
            runner.Measured += m => Dispatcher.Invoke(() => Keep(m));

            var usage = _settings.Usage;
            var result = await Task.Run(() => runner.RunAsync(chosen, usage, step, run.Token));
            ReadCurrent();
            if (result.Best is null)
            {
                Finish();
                Status("Hiçbir ağ ölçülemedi", BackOn(origin) + " Bir ağa tıklayınca sebebini görürsün.");
                return;
            }
            _selected = result.Best.Bssid;
            if (!result.Connected)
            {
                Finish();
                Status($"En iyisi {result.Best.Name}, ama bağlanılamadı", BackOn(origin));
                return;
            }
            if (optimize)
            {
                title = "Kart ayarları deneniyor";
                Progress.IsIndeterminate = true;
                _trials = await TuneAsync(runner, chosen.First(a => a.Bssid == result.Best.Bssid), result.Best, usage, step, run.Token);
            }
            Finish();
            Summary();
        }
        catch (Exception ex)
        {
            // Optimizing may already have settled on the best network, so the way back is not the runner's job alone.
            if (runner != null && origin != null)
                await Task.Run(() => runner.ReturnAsync(origin, new Progress<string>()));
            Finish();
            if (ex is OperationCanceledException) Status("Durduruldu", BackOn(origin));
            else
            {
                Problem(ex);
                StatusSub.Text += " " + BackOn(origin);
            }
        }
        finally
        {
            if (_closeWhenDone) Close();
        }

        void Finish()
        {
            _run = null;
            ReadCurrent();
            BusyBox.Visibility = Progress.Visibility = StopButton.Visibility = Visibility.Collapsed;
            Progress.IsIndeterminate = false;
            MeasureButton.Visibility = OptimizeButton.Visibility = Visibility.Visible;
            SetBusy(false);
            Render();
        }
    }

    /// <summary>Says what is true now, not what was tried.</summary>
    private string BackOn(Link? origin) =>
        origin is null ? Here()
        : _current?.Ssid == origin.Ssid ? $"Başladığın ağdasın: {origin.Ssid}."
        : $"Başladığın ağa ({origin.Ssid}) dönülemedi, Windows'tan bağlan. {Here()}";

    private void Keep(Measurement m)
    {
        _results[m.Bssid] = m;
        _history.Add(m);
        Store.AddHistory(m);
        Store.Log(m.Error is null ? "Bir ağ ölçüldü." : "Bir ağ ölçülemedi: " + m.Error);
        ReadCurrent();
        Render();
    }

    private async Task<IReadOnlyList<string>> TuneAsync(
        TestRunner runner, AccessPoint best, Measurement baseline, Usage usage, IProgress<string> step, CancellationToken ct)
    {
        if (baseline.Busy) return ["Arka planda indirme varken kart ayarı denenmedi. Sonucu ayırt edilemezdi."];
        if (_undo is null) return [UndoUnreadable];
        var card = _wlan!.Card;
        using var tuner = new ElevatedTuner(card, _wifi!);
        var options = CardSettings.Options(card, best);
        if (options.Count == 0) return ["Denenecek bir şey kalmadı, kartın bilinen ayarları zaten iyi durumda."];
        Status("Windows izin isteyecek", "Kart ayarlarını yalnız yönetici değiştirebilir. İşe yaramayan ayar geri alınır.");
        if (!await tuner.StartAsync(ct)) return ["Yönetici izni verilmedi, kart ayarlarına dokunulmadı."];

        // Written down before the first change, so "undo" survives even a crash.
        // If it cannot be written this throws, and nothing gets changed.
        var known = _undo.TryGetValue(card, out var originals) ? originals : _undo[card] = [];
        var before = known.Keys.ToHashSet();
        foreach (var o in options) known.TryAdd(o.Keyword, o.Old);
        Store.SaveUndo(_undo);

        var optimizer = new Optimizer(runner, tuner);
        optimizer.Measured += m => Dispatcher.Invoke(() => Keep(m));
        var trials = await Task.Run(() => optimizer.RunAsync(best, options, baseline, usage, step, ct));
        foreach (var t in trials)
            if (!t.Kept && !before.Contains(t.Keyword)) known.Remove(t.Keyword);
        if (known.Count == 0) _undo.Remove(card);
        Store.SaveUndo(_undo);
        return [.. trials.Select(t => t.Kept
            ? $"{t.Label}: {t.Before.Score} puandan {t.After!.Score} puana çıktı, tutuldu."
            : $"{t.Label}: işe yaramadı, geri alındı. {t.Note}".TrimEnd())];
    }

    private const string UndoUnreadable =
        "Eski kart ayarlarının kaydı okunamadı, bu yüzden kart ayarlarına dokunulmuyor. Kayıt: %LOCALAPPDATA%\\HangiAg\\kart-eski-hali.json";

    private async void OnUndo(object sender, RoutedEventArgs e)
    {
        if (_busy || _undo is null || _wifi is null) return;
        SetBusy(true);
        _undoing = true;
        Status("Eski kart ayarlarına dönülüyor", "Windows izin isteyecek, bağlantın kısa süre kesilecek.");
        var origin = _current;
        var refused = false;
        foreach (var (card, originals) in _undo.ToList())
        {
            using var tuner = new ElevatedTuner(card, _wifi);
            try
            {
                if (!await tuner.StartAsync(CancellationToken.None))
                {
                    refused = true;
                    continue;
                }
            }
            catch (Exception ex)
            {
                Store.Log(ex.ToString());
                continue;
            }
            foreach (var (keyword, value) in originals.ToList())
            {
                try
                {
                    await tuner.ApplyAsync(keyword, value, CancellationToken.None);
                    originals.Remove(keyword);
                    if (originals.Count == 0) _undo.Remove(card);
                    Store.SaveUndo(_undo);
                }
                catch (Exception ex)
                {
                    Store.Log(ex.ToString()); // keep going: the others can still be put back
                }
            }
        }
        if (origin != null) await Task.Run(() => new TestRunner(_wifi, new Meter(_wifi, r => new WindowsPinger(r), WifiHttp.Create)).ReturnAsync(origin, new Progress<string>()));
        ReadCurrent();
        _trials = [];
        var left = _undo.Sum(c => c.Value.Count);
        if (left == 0) Status("Kart ayarları eski halinde", BackOn(origin));
        else if (refused) Status("Ayarlar değişmedi", "Yönetici izni verilmedi.");
        else Status($"{left} kart ayarı geri alınamadı", "Kayıtları duruyor, yeniden deneyebilirsin. " + BackOn(origin));
        _undoing = false;
        SetBusy(false);
        Render();
        if (_closeWhenDone) Close();
    }

    // -- Downloads on this computer ---------------------------------------------------

    /// <summary>Does not let a measurement start on a line this computer is filling itself, unless the user insists.</summary>
    private async Task<BusyChoice> QuietLineAsync(CancellationToken ct)
    {
        var asked = false;
        while (true)
        {
            Status("Hat boş mu bakılıyor", "Bu bilgisayarda indirme varsa ölçüm yanıltır.");
            _traffic = await Traffic.SampleAsync(_wlan!.Card, ct);
            if (!_traffic.Busy) return BusyChoice.Clear;
            var who = _traffic.Program is { } p ? $"Büyük ihtimalle {p}" : "Bir program";
            Status(asked ? "Hat hâlâ dolu" : "Önce hattı boşaltalım", "Ölçüm bekliyor.");
            BusyTitle.Text = $"{who} arkada {_traffic.Mbps:0} Mbit/s indiriyor";
            BusyText.Text = "Bu sürerken ping yükselir, hız düşük görünür ve suç yanlış ağa kalır. Programı kapat ya da indirmeyi duraklat.";
            BusyClose.Content = _traffic.Program is { } q ? $"{q} programını kapat" : "";
            BusyClose.Visibility = _traffic.Program is null ? Visibility.Collapsed : Visibility.Visible;
            BusyBox.Visibility = Visibility.Visible;
            _busyAnswer = new TaskCompletionSource<BusyChoice>();
            var choice = await _busyAnswer.Task;
            BusyBox.Visibility = Visibility.Collapsed;
            if (choice != BusyChoice.Clear) return choice;
            asked = true;
        }
    }

    private async void OnBusyClose(object sender, RoutedEventArgs e)
    {
        if (_traffic is not { Program: not null } t) return;
        BusyClose.IsEnabled = false;
        var asked = Traffic.AskToClose(t);
        BusyText.Text = asked ? "Kapanması bekleniyor." : "Program kapanma isteğini almadı. Kendin kapat ya da indirmeyi duraklat, sonra devam et.";
        if (asked) await Task.Delay(6000);
        BusyClose.IsEnabled = true;
        if (asked) _busyAnswer?.TrySetResult(BusyChoice.Clear);
    }

    private void OnBusyAgain(object sender, RoutedEventArgs e) => _busyAnswer?.TrySetResult(BusyChoice.Clear);
    private void OnBusyIgnore(object sender, RoutedEventArgs e) => _busyAnswer?.TrySetResult(BusyChoice.Ignore);
    private void OnBusyCancel(object sender, RoutedEventArgs e) => _busyAnswer?.TrySetResult(BusyChoice.Cancel);

    // -- Other actions ------------------------------------------------------------------

    private async void OnConnect(object sender, RoutedEventArgs e)
    {
        var ap = Mine.FirstOrDefault(a => a.Bssid == _selected);
        if (_busy || _wifi is null || ap is null) return;
        SetBusy(true);
        Status($"{ap.Name} ağına bağlanılıyor", "");
        try
        {
            var ok = false;
            foreach (var profile in ap.Profiles)
                if (ok = await _wifi.ConnectAsync(profile, ap.Bssid, CancellationToken.None)) break;
            ReadCurrent();
            if (ok) Summary();
            else Status($"{ap.Name} ağına bağlanılamadı", "Sinyal çok zayıf ya da kayıtlı şifre eski olabilir.");
        }
        catch (Exception ex)
        {
            Problem(ex);
        }
        SetBusy(false);
        Render();
    }

    private void OnUsage(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        _settings.Usage = Enum.Parse<Usage>((string)((RadioButton)sender).Tag);
        Store.Save(_settings);
        if (Best is { } best) _selected = best.Bssid;
        Summary();
        Render();
    }

    private void OnInclude(object sender, RoutedEventArgs e)
    {
        var box = (CheckBox)sender;
        var row = (RowView)box.DataContext;
        if (box.IsChecked == true) _settings.Skipped.Remove(row.Bssid);
        else _settings.Skipped.Add(row.Bssid);
        Store.Save(_settings);
    }

    private void OnSelect(object sender, SelectionChangedEventArgs e)
    {
        if (_rendering || Rows.SelectedItem is not RowView row) return;
        _selected = row.Bssid;
        RenderPath();
        RenderRadar();
        RenderDetail();
    }

    private void OnListWheel(object sender, MouseWheelEventArgs e)
    {
        // The list never scrolls by itself, so hand the wheel to the page.
        e.Handled = true;
        ((UIElement)Rows.Parent).RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_run != null)
        {
            // Do not leave the computer on a network or setting it was only trying out.
            e.Cancel = true;
            _closeWhenDone = true;
            OnStop(this, new RoutedEventArgs());
        }
        else if (_undoing)
        {
            e.Cancel = true; // half the settings back would be worse than waiting a moment
            _closeWhenDone = true;
        }
        base.OnClosing(e);
    }

    // -- State to screen ------------------------------------------------------------------

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ScanButton.IsEnabled = MeasureButton.IsEnabled = OptimizeButton.IsEnabled = UndoButton.IsEnabled = UsagePanel.IsEnabled = !busy;
    }

    private void Status(string title, string sub)
    {
        StatusText.Text = title;
        StatusSub.Text = sub;
    }

    private void Problem(Exception e)
    {
        Store.Log(e.ToString());
        if (e is WlanException { LocationDenied: true })
            Status("Windows konum izni kapalı", "Windows ağ adlarını yalnız konum izniyle gösterir. Ayarlar > Gizlilik ve güvenlik > Konum bölümünde konumu ve masaüstü uygulamalarının erişimini aç, sonra yeniden tara.");
        else Status("Bir sorun oldu", e.Message);
    }

    private void ReadCurrent()
    {
        try { _current = _wifi?.Current(); }
        catch (WlanException) { _current = null; }
    }

    private string Here() => _current is null ? "Şu an bir ağa bağlı değilsin."
        : $"Bağlı olduğun ağ: {_all.FirstOrDefault(a => a.Bssid == _current.Bssid)?.Name ?? _current.Ssid}.";

    private void Summary()
    {
        if (Best is not { } best)
        {
            if (Mine.Any()) Status("Hangi ağ daha iyi, ölçelim", Here() + " Listedeki puanlar şimdilik sinyale ve kalabalığa bakan bir tahmin.");
            else Status("Kayıtlı ağ görünmüyor", "Önce Windows'tan bir ağa bağlan, sonra yeniden tara.");
            return;
        }
        var v = Scoring.For(_settings.Usage, best);
        var job = UsageName(_settings.Usage);
        var title = v.Grade == Grade.Bad ? $"{job} için hepsi kötü, en az kötüsü {best.Name}" : $"{job} için en iyisi {best.Name}";
        var tail = best.Busy ? " Arkada indirme vardı, sonuca güvenme." : _current?.Bssid == best.Bssid ? " Şu an bu ağdasın." : " " + Here();
        Status(title, v.Reason + tail);
    }

    private Brush Res(string key) => (Brush)FindResource(key);
    private static string Text(Grade g) => g switch { Grade.Good => "İyi", Grade.Fair => "Orta", Grade.Bad => "Kötü", _ => "Ölçülemedi" };
    private static string Key(Grade g) => g switch { Grade.Good => "Good", Grade.Fair => "Fair", Grade.Bad => "Bad", _ => "Muted" };
    private static string Mbit(double v) => v >= 10 ? $"{v:0}" : $"{v:0.0}";
    private static string Mbit(Speed? s) => s is null ? "?" : Mbit(s.Average);

    private void Render()
    {
        var best = Best;
        var rows = Mine.Select(a => (a, m: _results.GetValueOrDefault(a.Bssid)))
            .OrderByDescending(x => x.a.Bssid == best?.Bssid)
            .ThenByDescending(x => x.m is { Error: null })
            .ThenByDescending(x => x.m is { Error: null } ? Scoring.For(_settings.Usage, x.m).Score : Radio.Estimate(x.a))
            .Select(x => RowOf(x.a, x.m, best)).ToList();
        _rendering = true;
        Rows.ItemsSource = rows;
        Rows.SelectedItem = rows.FirstOrDefault(r => r.Bssid == _selected);
        _rendering = false;
        var others = _all.Where(a => !a.Saved).Select(a => a.Ssid).Distinct().Order().ToList();
        OthersText.Text = others.Count == 0 ? "" :
            $"Windows'ta kayıtlı olmayanlar: {string.Join(", ", others)}. Biri seninse Windows'tan bir kez bağlan, sonra yeniden tara.";
        UndoButton.Visibility = _undo is { Count: > 0 } && _run is null ? Visibility.Visible : Visibility.Collapsed;
        RenderPath();
        RenderRadar();
        RenderDetail();
    }

    private RowView RowOf(AccessPoint a, Measurement? m, Measurement? best)
    {
        var v = Scoring.For(_settings.Usage, m);
        var here = _current?.Bssid == a.Bssid;
        var speed = here ? _current!.LinkDown : m?.LinkDown ?? 0;
        return new RowView(
            a.Bssid, a.Name, here && best?.Bssid == a.Bssid ? "önerilen, bağlı" : here ? "bağlı" : best?.Bssid == a.Bssid ? "önerilen" : "",
            !_settings.Skipped.Contains(a.Bssid),
            m is null ? $"~{Radio.Estimate(a)}" : v.Grade == Grade.Unknown ? "-" : $"{Text(v.Grade)} {v.Score}",
            Res(Key(v.Grade)),
            m is null ? "Henüz ölçülmedi, puan tahmin" : m.Error ?? $"{m.Internet?.Median:0} ms, {Mbit(m.Down)} indirme, {Mbit(m.Up)} yükleme",
            $"Sinyal %{a.Signal}" + (speed > 0 ? $", bağlantı {speed:0} Mbit/s" : "") + (a.Stations is { } s ? $", {s} cihaz, kanal %{a.ChannelUse} dolu" : ""));
    }

    /// <summary>The way from this computer to the internet, with the slow part standing out.</summary>
    private void RenderPath()
    {
        PathGrid.Children.Clear();
        PathGrid.ColumnDefinitions.Clear();
        var a = Mine.FirstOrDefault(x => x.Bssid == _selected);
        var m = a is null ? null : _results.GetValueOrDefault(a.Bssid);
        var ok = m is { Error: null } ? m : null;
        var stops = new List<(string Name, string Sub)> { ("Bilgisayar", a is null ? "" : $"sinyal %{a.Signal}") };
        var legs = new List<double?>();
        var total = ok?.Internet is { Answered: true } net ? net.Median : (double?)null;
        var modem = ok?.Gateway is { Answered: true } g && (total is null || g.Median <= total + 5) ? g.Median : (double?)null;
        if (ok?.Repeater is { } r)
        {
            stops.Add(("Güçlendirici", a!.Ssid));
            legs.Add(r.Median);
            legs.Add(modem - r.Median);
        }
        else legs.Add(modem);
        stops.Add(("Modem", ok != null && modem is null ? "ping'e yanıtı güvenilmez" : ok?.Repeater is null && a != null ? a.Ssid : ""));
        legs.Add(total - modem);
        stops.Add(("İnternet", total is { } t ? $"toplam {t:0} ms" : ""));

        for (var i = 0; i < stops.Count; i++)
        {
            Column(GridLength.Auto, Stop(stops[i].Name, stops[i].Sub));
            if (i < legs.Count) Column(new GridLength(1, GridUnitType.Star), Leg(legs[i]));
        }

        void Column(GridLength width, UIElement content)
        {
            Grid.SetColumn(content, PathGrid.ColumnDefinitions.Count);
            PathGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = width });
            PathGrid.Children.Add(content);
        }
    }

    private StackPanel Stop(string name, string sub) => new()
    {
        MinWidth = 96, Margin = new Thickness(4, 0, 4, 0),
        Children =
        {
            new Ellipse { Width = 14, Height = 14, Fill = Res("Text"), Margin = new Thickness(0, 27, 0, 8) },
            new TextBlock { Text = name, FontWeight = FontWeights.SemiBold, TextAlignment = TextAlignment.Center },
            new TextBlock { Text = sub, FontSize = 12.5, Foreground = Res("Muted"), TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 130 },
        },
    };

    private Grid Leg(double? ms)
    {
        var (key, word, thick) = ms switch
        {
            null => ("Line", "", 3.0),
            < 30 => ("Good", "iyi", 3.0),
            < 70 => ("Fair", "biraz yavaş", 5.0),
            _ => ("Bad", "yavaş kısım burası", 8.0),
        };
        return new Grid
        {
            Height = 90, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(-34, 0, -34, 0),
            Children =
            {
                new TextBlock { Text = ms is { } v ? $"{Math.Max(0, v):0} ms" : "", FontFamily = new FontFamily("Bahnschrift, Segoe UI"), FontSize = 20, Foreground = Res(key), HorizontalAlignment = HorizontalAlignment.Center },
                new Border { Height = thick, CornerRadius = new CornerRadius(thick / 2), Background = Res(key), VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 34 - thick / 2, 0, 0) },
                new TextBlock { Text = word, FontSize = 12.5, Foreground = Res("Muted"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 46, 0, 0) },
            },
        };
    }

    private void RenderRadar()
    {
        Radar.Children.Clear();
        const double cx = 130, cy = 112;
        foreach (var r in new[] { 36, 70, 104 })
            Put(new Ellipse { Width = r * 2, Height = r * 2, Stroke = Res("Line"), StrokeThickness = 1 }, cx - r, cy - r);
        Put(new Ellipse { Width = 8, Height = 8, Fill = Res("Text") }, cx - 4, cy - 4);

        var list = _all.OrderByDescending(a => a.Saved).ThenBy(a => a.Bssid).ToList();
        var saved = Math.Max(1, list.Count(a => a.Saved));
        for (var i = 0; i < list.Count; i++)
        {
            var a = list[i];
            // Saved networks share the circle evenly so their labels stay apart, neighbours go in between.
            var angle = (a.Saved ? i : i - saved + 0.5) * 2 * Math.PI / saved - Math.PI / 2 + (i >= 2 * saved ? 0.3 : 0);
            var far = 44 + (100 - Math.Clamp(a.Signal, 0, 100)) * 0.6;
            double x = cx + far * Math.Cos(angle), y = cy + far * Math.Sin(angle), size = a.Saved ? 13 : 7;
            var fill = a.Saved ? Res(Key(Scoring.For(_settings.Usage, _results.GetValueOrDefault(a.Bssid)).Grade)) : Res("Line");
            if (a.Bssid == _selected)
                Put(new Ellipse { Width = size + 10, Height = size + 10, Stroke = Res("Accent"), StrokeThickness = 2 }, x - size / 2 - 5, y - size / 2 - 5);
            var dot = new Ellipse { Width = size, Height = size, Fill = fill, ToolTip = $"{a.Name}, sinyal %{a.Signal}" };
            Put(dot, x - size / 2, y - size / 2);
            if (!a.Saved) continue;
            dot.Cursor = Cursors.Hand;
            dot.MouseLeftButtonUp += (_, _) => { _selected = a.Bssid; Render(); };
            Put(new TextBlock { Text = a.Name.Replace(" GHz", ""), FontSize = 12, Foreground = Res("Muted"), Width = 84, TextAlignment = TextAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis },
                Math.Clamp(x - 42, 0, 176), y + size / 2 + 4);
        }
    }

    private void Put(UIElement e, double x, double y)
    {
        Canvas.SetLeft(e, x);
        Canvas.SetTop(e, y);
        Radar.Children.Add(e);
    }

    private void RenderDetail()
    {
        var a = Mine.FirstOrDefault(x => x.Bssid == _selected);
        DetailBox.Visibility = a is null ? Visibility.Collapsed : Visibility.Visible;
        if (a is null)
        {
            Tips.ItemsSource = new[] { "Bir ağa bağlanıp ölçünce tavsiyeler burada çıkar." };
            HistoryBox.Visibility = Visibility.Collapsed;
            return;
        }
        var m = _results.GetValueOrDefault(a.Bssid);
        var ok = m is { Error: null } ? m : null;
        var here = _current?.Bssid == a.Bssid;
        DetailName.Text = a.Name;
        DetailReason.Text = m is null ? "Henüz ölçülmedi. Şimdilik yalnız havadan okunanlar var." : m.Error is null ? Scoring.For(_settings.Usage, m).Reason : "Ölçülemedi.";
        ConnectButton.Content = here ? "Bağlısın" : "Bağlan";
        ConnectButton.IsEnabled = !here && !_busy;

        JobPanel.Children.Clear();
        if (ok != null)
            foreach (var job in new[] { Usage.Game, Usage.Download, Usage.Video })
            {
                var v = Scoring.For(job, ok);
                JobPanel.Children.Add(new Border
                {
                    Background = Res("Page"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(5, 0, 5, 0), ToolTip = v.Reason,
                    Child = new StackPanel
                    {
                        Children =
                        {
                            new TextBlock { Text = UsageName(job), FontSize = 12.5, Foreground = Res("Muted") },
                            new TextBlock { Text = Text(v.Grade), FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = Res(Key(v.Grade)) },
                        },
                    },
                });
            }

        var link = here ? (Down: _current!.LinkDown, Up: _current.LinkUp) : (Down: ok?.LinkDown ?? 0, Up: ok?.LinkUp ?? 0);
        Cards.ItemsSource = new List<Card>
        {
            new("Ping", ok?.Internet is { } p ? p.Answered ? $"{p.Median:0} ms" : "Yanıt yok" : "-", "Tepki süresi"),
            new("Dalgalanma", ok?.Internet is { Answered: true } j ? $"{j.Jitter:0} ms" : "-", "Yüksekse oyun takılır"),
            new("Paket kaybı", ok?.Internet is { } l ? $"%{l.LossPct:0.#}" : "-", "Sıfır olmalı"),
            new("Yük altında ping", ok?.LoadIncrease is { } inc ? $"+{inc:0} ms" : "-", "İndirme sürerken artış"),
            new("İndirme", ok?.Down is { } d ? $"{Mbit(d)} Mbit/s" : "-", ok?.Down is { } w ? $"En kötü anda {Mbit(w.WorstSecond)}" : "Oyun yükleme, film"),
            new("Yükleme", ok?.Up is { } u ? $"{Mbit(u)} Mbit/s" : "-", "Dosya gönderme, yayın"),
            new("Sinyal", $"%{a.Signal}", $"{a.Rssi} dBm, kanal {a.Channel}"),
            new("Bağlantı hızı", link.Down > 0 ? $"{link.Down:0} Mbit/s" : "-", link.Down > 0 ? $"Yükleme {link.Up:0}, {Radio.Generation(a.Phy)}" : Radio.Generation(a.Phy)),
            new("Kalabalık", a.Stations is { } s ? $"{s} cihaz" : "Bilinmiyor", a.ChannelUse is { } c ? $"Kanal %{c} dolu" : "Bu cihaz bildirmiyor"),
            new("Kanaldaki komşular", $"{Radio.Overlapping(a, _all)} ağ", "Aynı ya da yakın kanalda"),
        };

        Tips.ItemsSource = m is null ? ["Önce ölç. Sonra burada bu ağa özel tavsiye çıkar."]
            : Advice.ForNetwork(a, m, _all).Concat(_run is null ? Advice.ForHome(_results.Values) : []).ToList();
        if (_undo is null && _trials.Count == 0) _trials = [UndoUnreadable];
        Trials.ItemsSource = _trials;
        TrialBox.Visibility = _trials.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        var past = _history.Where(h => h.Bssid == a.Bssid && h.Error is null).TakeLast(5).Reverse()
            .Select(h => $"{h.At:dd.MM HH:mm}   {h.Internet?.Median:0} ms, {Mbit(h.Down)} indirme, {Mbit(h.Up)} yükleme{(h.Busy ? ", arkada indirme vardı" : "")}").ToList();
        History.ItemsSource = past;
        HistoryBox.Visibility = past.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    }
}
