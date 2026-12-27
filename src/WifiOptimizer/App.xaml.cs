using System.Windows;
using WifiOptimizer.Core;
using WifiOptimizer.Native;

namespace WifiOptimizer;

public partial class App : Application
{
    private Mutex? _only;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is [ElevatedTuner.Argument, var pipe, var card])
        {
            // The elevated copy: no window, only the few card settings it knows.
            try { ElevatedTuner.Serve(pipe, card); }
            catch (Exception) { } // the window sees the broken pipe and reports it
            Shutdown();
            return;
        }
        DispatcherUnhandledException += (_, args) =>
        {
            Store.Log("Beklenmeyen hata: " + args.Exception);
            MessageBox.Show("Beklenmeyen bir hata oldu: " + args.Exception.Message + "\n\nAyrıntı: " + Store.Folder, "Wi-Fi Optimizer");
            args.Handled = true;
        };
        // Two copies would pull the Wi-Fi card in different directions.
        _only = new Mutex(true, @"Local\WifiOptimizer", out var first);
        if (!first)
        {
            MessageBox.Show("Wi-Fi Optimizer zaten açık.", "Wi-Fi Optimizer");
            Shutdown();
            return;
        }
        SpeedTest.OnProblem = p => Store.Log("Hız testi: " + p.Message.ReplaceLineEndings(" "));
        ThreadPool.SetMinThreads(64, 16); // each running ping holds a thread for up to a second
        Palette.Apply(Resources);
        new MainWindow().Show();
    }
}
