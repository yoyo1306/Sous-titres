using Microsoft.UI.Xaml;
using System.Threading;

namespace SousTitresFR;

public partial class App : Application
{
    private const string MutexName = "SousTitres_SingleInstance_Mutex";
    private const string ToggleEventName = "SousTitres_ToggleVisibility_Event";

    private Mutex? _mutex;
    private EventWaitHandle? _toggleEvent;
    private CancellationTokenSource? _ipcCts;
    private MainWindow? _mainWindow;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            try
            {
                System.IO.Directory.CreateDirectory(Models.AppSettings.BaseDir);
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(Models.AppSettings.BaseDir, "crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {e.Message}\r\n{e.Exception}\r\n\r\n");
            }
            catch { }
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var cmdArgs = Environment.GetCommandLineArgs();
        if (cmdArgs.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)))
        {
            _ = RunSelfTestAsync();
            return;
        }

        _mutex = new Mutex(true, MutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(ToggleEventName);
                evt.Set();
            }
            catch { }
            Exit();
            return;
        }

        _toggleEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ToggleEventName);
        _ipcCts = new CancellationTokenSource();

        _mainWindow = new MainWindow();
        _mainWindow.Activate();
        StartIpcListener(_ipcCts.Token);
    }

    private void StartIpcListener(CancellationToken ct)
    {
        Task.Run(() =>
        {
            while (!ct.IsCancellationRequested)
            {
                if (_toggleEvent != null && _toggleEvent.WaitOne(300))
                {
                    _mainWindow?.DispatcherQueue.TryEnqueue(() => _mainWindow.ToggleBarVisibility());
                }
            }
        }, ct);
    }

    public void ExitApplication()
    {
        _ipcCts?.Cancel();
        _mainWindow?.ForceClose();
        _toggleEvent?.Dispose();
        try { _mutex?.ReleaseMutex(); } catch { }
        _mutex?.Dispose();
        Exit();
    }

    private async Task RunSelfTestAsync()
    {
        var logPath = System.IO.Path.Combine(Models.AppSettings.BaseDir, "selftest.log");
        var lines = new List<string>();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var whisper = new Engines.WhisperEngine();
            using var translator = new Engines.TranslateGemmaEngine();

            await Task.WhenAll(
                whisper.InitializeAsync(Models.AppSettings.WhisperModelPath),
                translator.InitializeAsync(Models.AppSettings.LlamaServerPath, Models.AppSettings.TranslateModelPath));

            lines.Add($"INIT_OK_MS={sw.ElapsedMilliseconds}");
            lines.Add($"WHISPER_LIB={Whisper.net.LibraryLoader.RuntimeOptions.LoadedLibrary}");
            var fr = await translator.TranslateAsync("Now what the fuck is the Wi-Fi password? Let's see.");
            lines.Add($"FR={fr}");
            lines.Add("SELFTEST_PASS");
        }
        catch (Exception ex)
        {
            lines.Add($"SELFTEST_FAIL={ex}");
        }
        finally
        {
            System.IO.Directory.CreateDirectory(Models.AppSettings.BaseDir);
            System.IO.File.WriteAllLines(logPath, lines);
            Exit();
        }
    }
}
