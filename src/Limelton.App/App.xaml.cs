using System.IO;
using System.Net.Http;
using System.Windows;
using Limelton.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Limelton.App;

public partial class App : Application
{
    public static readonly string DataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Limelton");
    private static readonly string SettingsPath = Path.Combine(DataDir, "settings.json");
    private static readonly string DbPath = Path.Combine(DataDir, "limelton.db");

    private Mutex? _singleInstance;
    private EventWaitHandle? _showSignal;
    private SqliteStore? _store;
    private Forms.NotifyIcon? _tray;
    private Forms.ToolStripMenuItem? _pauseItem;
    private Forms.ToolStripMenuItem? _showsItem;
    private MainWindow? _window;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private Drawing.Icon? _green, _amber, _red;
    private string _showsSignature = "";

    public LimeltonSettings Settings { get; private set; } = new();
    public Bridge? Bridge { get; private set; }
    public bool HasApiKey => !string.IsNullOrEmpty(CredentialStore.Read());

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // An unexpected error in the window must never stop Limelton in the middle of a show.
        DispatcherUnhandledException += (_, args) =>
        {
            Report($"Unexpected error in the window: {args.Exception.Message}");
            args.Handled = true;
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Dispatcher.BeginInvoke(() => Report($"Unexpected background error: {args.Exception.InnerException?.Message ?? args.Exception.Message}"));
            args.SetObserved();
        };

        // Starting Limelton again just opens the window of the copy that's already running.
        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, "Limelton.ShowWindow");
        _singleInstance = new Mutex(true, "Limelton.SingleInstance", out var first);
        if (!first)
        {
            _showSignal.Set();
            Shutdown();
            return;
        }
        ThreadPool.RegisterWaitForSingleObject(_showSignal,
            (_, _) => Dispatcher.BeginInvoke(ShowWindow), null, Timeout.Infinite, executeOnlyOnce: false);

        Directory.CreateDirectory(DataDir);
        Settings = LimeltonSettings.Load(SettingsPath);
        _store = new SqliteStore(DbPath);

        _green = Dot(Drawing.Color.FromArgb(46, 160, 67));
        _amber = Dot(Drawing.Color.FromArgb(219, 154, 4));
        _red = Dot(Drawing.Color.FromArgb(207, 34, 46));

        _window = new MainWindow(this);
        foreach (var line in _store.RecentLog(200)) _window.AppendLog(line);
        CreateTray();
        StartBridge();

        ShowWindow();
    }

    private void CreateTray()
    {
        _pauseItem = new Forms.ToolStripMenuItem("Pause adding requests", null, (_, _) => TogglePause());
        _showsItem = new Forms.ToolStripMenuItem("LimeDJ show");
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add(new Forms.ToolStripMenuItem("Open Limelton", null, (_, _) => ShowWindow()) { Font = new Drawing.Font(menu.Font, Drawing.FontStyle.Bold) });
        menu.Items.Add(_pauseItem);
        menu.Items.Add(_showsItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Help", null, (_, _) => OpenHelp()));
        menu.Items.Add(new Forms.ToolStripMenuItem("About Limelton", null, (_, _) => ShowAbout()));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add(new Forms.ToolStripMenuItem("Exit", null, async (_, _) => await ExitAsync()));

        _tray = new Forms.NotifyIcon { Icon = _amber, Text = "Limelton: starting", Visible = true, ContextMenuStrip = menu };
        _tray.MouseClick += (_, args) => { if (args.Button == Forms.MouseButtons.Left) ShowWindow(); };
    }

    public void ShowWindow()
    {
        if (_window is null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    /// <summary>Opens a help page (in the Help folder next to Limelton.exe) in the default browser.</summary>
    public void OpenHelp(string page = "index.html")
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Help", page);
        if (!File.Exists(path))
        {
            MessageBox.Show($"The help files are missing. Expected:\n{path}", "Limelton", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
    }

    public void ShowAbout()
    {
        ShowWindow();
        var about = new AboutWindow(this) { Owner = _window };
        about.ShowDialog();
    }

    public BridgeStatus? LastStatus { get; private set; }

    /// <summary>Writes a line to the Activity list and the log, without throwing.</summary>
    private void Report(string message)
    {
        var line = new LogLine(DateTimeOffset.UtcNow, message);
        try { _store?.Log(line.At, message); } catch (Exception) { /* logging must not fail */ }
        _window?.AppendLog(line);
    }

    public void TogglePause()
    {
        if (Bridge is null) return;
        Bridge.Paused = !Bridge.Paused;
    }

    public void SelectShow(string? token)
    {
        Bridge?.SelectShow(token);
        Settings.Save(SettingsPath);
    }

    /// <summary>Saves settings (and the API key, if a new one was entered) and restarts the bridge.</summary>
    public async Task ApplySettingsAsync(string? newApiKey)
    {
        if (!string.IsNullOrWhiteSpace(newApiKey)) CredentialStore.Write(newApiKey.Trim());
        Settings.Save(SettingsPath);
        await StopBridgeAsync();
        StartBridge();
    }

    private void StartBridge()
    {
        var key = CredentialStore.Read();
        var limeDj = string.IsNullOrEmpty(key) ? null : new LimeDjClient(new HttpClient(), key);

        var ableSet = new AbleSetClient(new HttpClient(), AbleSetUri(), Settings.AbleSetPassword);

        var engine = new QueueEngine(Settings.ToEngineOptions(), _store!);
        engine.Logged += line => Dispatcher.BeginInvoke(() => _window?.AppendLog(line));

        var wasPaused = Bridge?.Paused ?? false;
        Bridge = new Bridge(limeDj, ableSet, engine, Settings, TimeProvider.System) { Paused = wasPaused };
        Bridge.StatusChanged += status => Dispatcher.BeginInvoke(() => OnStatus(status));

        _cts = new CancellationTokenSource();
        var bridge = Bridge;
        var token = _cts.Token;
        _loop = Task.Run(() => bridge.RunAsync(token));
    }

    /// <summary>The AbleSet address from settings; the default if settings.json holds something invalid.</summary>
    private Uri AbleSetUri()
    {
        var url = (Settings.AbleSetUrl ?? "").Trim();
        if (!url.Contains("://")) url = "http://" + url;
        if (!url.EndsWith('/')) url += "/";
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https") return uri;

        Report($"AbleSet address \"{Settings.AbleSetUrl}\" isn't valid; using http://127.0.0.1");
        return new Uri("http://127.0.0.1/");
    }

    private async Task StopBridgeAsync()
    {
        if (_cts is null) return;
        await _cts.CancelAsync();
        try { if (_loop is not null) await _loop; } catch (OperationCanceledException) { }
        _cts.Dispose();
        _cts = null;
    }

    private void OnStatus(BridgeStatus status)
    {
        LastStatus = status;
        _window?.Update(status);
        if (_tray is null) return;

        var problem = !status.LimeDjOk || !status.AbleSetOk;
        var waiting = status.Paused || status.Show is null;
        _tray.Icon = problem ? _red : waiting ? _amber : _green;

        var text = problem
            ? $"Limelton: {(!status.AbleSetOk ? "AbleSet not connected" : status.LimeDjText)}"
            : status.Paused ? "Limelton: paused"
            : status.Show is null ? "Limelton: choose a LimeDJ show"
            : $"Limelton: {status.Entries.Count(x => x.State == EntryState.Added)} queued, {status.Entries.Count(x => x.State is EntryState.Waiting or EntryState.Held)} waiting";
        _tray.Text = text.Length > 120 ? text[..120] : text;

        _pauseItem!.Text = status.Paused ? "Resume adding requests" : "Pause adding requests";
        _pauseItem.Checked = status.Paused;

        var signature = string.Join('|', status.Shows.Select(s => s.Token)) + "#" + status.Show?.Token;
        if (signature != _showsSignature)
        {
            _showsSignature = signature;
            _showsItem!.DropDownItems.Clear();
            if (status.Shows.Count == 0) _showsItem.DropDownItems.Add(new Forms.ToolStripMenuItem("No active shows") { Enabled = false });
            foreach (var show in status.Shows)
            {
                var token = show.Token;
                _showsItem.DropDownItems.Add(new Forms.ToolStripMenuItem(global::Limelton.App.MainWindow.ShowLabel(show), null, (_, _) => SelectShow(token))
                {
                    Checked = show.Token == status.Show?.Token,
                });
            }
        }
    }

    private async Task ExitAsync()
    {
        await StopBridgeAsync();
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
        _store?.Dispose();
        _window?.ForceClose();
        Shutdown();
    }

    private static Drawing.Icon Dot(Drawing.Color color)
    {
        using var bmp = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var fill = new Drawing.SolidBrush(color);
            g.FillEllipse(fill, 2, 2, 28, 28);
            using var font = new Drawing.Font("Segoe UI", 15, Drawing.FontStyle.Bold, Drawing.GraphicsUnit.Pixel);
            var size = g.MeasureString("L", font);
            g.DrawString("L", font, Drawing.Brushes.White, (32 - size.Width) / 2, (32 - size.Height) / 2);
        }
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }
}
