using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Limelton.Core;

namespace Limelton.App;

public partial class MainWindow : Window
{
    private const int MaxLogLines = 500;
    private const int MaxClosedRows = 30;

    private static readonly Brush Green = new SolidColorBrush(Color.FromRgb(46, 160, 67));
    private static readonly Brush Red = new SolidColorBrush(Color.FromRgb(207, 34, 46));
    private static readonly Brush Amber = new SolidColorBrush(Color.FromRgb(219, 154, 4));

    private readonly App _app;
    private readonly ObservableCollection<RequestRow> _rows = new();
    private bool _updatingShows;
    private bool _closing;
    private string _showsSignature = "";

    public MainWindow(App app)
    {
        _app = app;
        InitializeComponent();
        QueueList.ItemsSource = _rows;
        LoadSettingsIntoForm();
        Closing += (_, e) => { if (!_closing) { e.Cancel = true; Hide(); } };
    }

    public void ForceClose() { _closing = true; Close(); }

    public static string ShowLabel(LimeShow show) =>
        show.Date is { } d ? $"{show.Name} ({d.ToString("MMM d, yyyy", CultureInfo.CurrentCulture)})" : show.Name;

    public void AppendLog(LogLine line)
    {
        LogList.Items.Add($"{line.At.ToLocalTime():HH:mm:ss}  {line.Message}");
        while (LogList.Items.Count > MaxLogLines) LogList.Items.RemoveAt(0);
        LogList.ScrollIntoView(LogList.Items[^1]);
    }

    public void Update(BridgeStatus status)
    {
        LimeDot.Fill = status.LimeDjOk ? (status.Show is null ? Amber : Green) : Red;
        LimeText.Text = status.LimeDjText;
        AbleDot.Fill = status.AbleSetOk ? Green : Red;
        AbleText.Text = status.AbleSetText;
        CurrentText.Text = status.CurrentSong ?? "-";
        NextText.Text = status.NextSong ?? "-";

        PauseButton.Content = status.Paused ? "Resume" : "Pause";
        PauseButton.Background = status.Paused ? Amber : SystemColors.ControlBrush;

        UpdateShows(status);
        UpdateRows(status);
    }

    private void UpdateShows(BridgeStatus status)
    {
        var signature = string.Join('|', status.Shows.Select(s => s.Token)) + "#" + status.Show?.Token;
        if (signature == _showsSignature) return;
        _showsSignature = signature;

        _updatingShows = true;
        ShowBox.Items.Clear();
        foreach (var show in status.Shows)
        {
            var item = new ComboBoxItem { Content = ShowLabel(show), Tag = show.Token };
            ShowBox.Items.Add(item);
            if (show.Token == status.Show?.Token) ShowBox.SelectedItem = item;
        }
        _updatingShows = false;
    }

    private void UpdateRows(BridgeStatus status)
    {
        var open = status.Entries.Where(e => e.IsOpen);
        var closed = status.Entries.Where(e => !e.IsOpen).OrderByDescending(e => e.RequestedAt).Take(MaxClosedRows);
        var wanted = open.Concat(closed).ToList();

        for (var i = 0; i < wanted.Count; i++)
        {
            var e = wanted[i];
            var existing = -1;
            for (var j = i; j < _rows.Count; j++) if (_rows[j].Key == e.Key) { existing = j; break; }
            if (existing < 0) _rows.Insert(i, new RequestRow(e.Key));
            else if (existing != i) _rows.Move(existing, i);
            _rows[i].Refresh(e, status.Now, _app.Settings.GraceSeconds);
        }
        while (_rows.Count > wanted.Count) _rows.RemoveAt(_rows.Count - 1);
    }

    private void LoadSettingsIntoForm()
    {
        AbleSetUrlBox.Text = _app.Settings.AbleSetUrl;
        GraceBox.Text = _app.Settings.GraceSeconds.ToString(CultureInfo.InvariantCulture);
        ApiKeyHint.Text = _app.HasApiKey ? "Saved. Leave empty to keep it." : "Paste the key from the LimeDJ dashboard.";
        AutoStartBox.IsChecked = AutoStart.IsEnabled;
        if (!_app.HasApiKey) SettingsExpander.IsExpanded = true;
    }

    private async void SaveSettings_Click(object sender, RoutedEventArgs e)
    {
        if (!int.TryParse(GraceBox.Text, out var grace) || grace < 0 || grace > 600)
        {
            SettingsMessage.Text = "Veto window must be 0 to 600 seconds.";
            return;
        }
        if (!Uri.TryCreate(AbleSetUrlBox.Text.Contains("://") ? AbleSetUrlBox.Text : "http://" + AbleSetUrlBox.Text, UriKind.Absolute, out _))
        {
            SettingsMessage.Text = "AbleSet address isn't a valid web address.";
            return;
        }

        _app.Settings.AbleSetUrl = AbleSetUrlBox.Text.Trim();
        _app.Settings.GraceSeconds = grace;
        try
        {
            AutoStart.Set(AutoStartBox.IsChecked == true);
            await _app.ApplySettingsAsync(ApiKeyBox.Password);
            ApiKeyBox.Clear();
            LoadSettingsIntoForm();
            SettingsMessage.Text = "Saved.";
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.IO.IOException or UnauthorizedAccessException)
        {
            SettingsMessage.Text = ex is InvalidOperationException ? ex.Message : $"Couldn't save settings: {ex.Message}";
        }
    }

    private void PauseButton_Click(object sender, RoutedEventArgs e) => _app.TogglePause();
    private void Help_Click(object sender, RoutedEventArgs e) => _app.OpenHelp();
    private void About_Click(object sender, RoutedEventArgs e) => _app.ShowAbout();

    private void ShowBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingShows || ShowBox.SelectedItem is not ComboBoxItem { Tag: string token }) return;
        _app.SelectShow(token);
    }

    private void AddNow_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string key }) _app.Bridge?.AddNow(key);
    }

    private void Skip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: string key }) _app.Bridge?.Skip(key);
    }
}

/// <summary>One row in the request list.</summary>
public sealed class RequestRow(string key) : INotifyPropertyChanged
{
    public string Key { get; } = key;
    public string Time { get; private set; } = "";
    public string Song { get; private set; } = "";
    public string Singer { get; private set; } = "";
    public string Status { get; private set; } = "";
    public Visibility AddNowVisibility { get; private set; } = Visibility.Collapsed;
    public Visibility SkipVisibility { get; private set; } = Visibility.Collapsed;

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Refresh(RequestEntry e, DateTimeOffset now, int graceSeconds)
    {
        Set(e.RequestedAt.ToLocalTime().ToString("HH:mm", CultureInfo.CurrentCulture), Time, v => Time = v);
        Set(e.SongName ?? e.Song, Song, v => Song = v);
        Set(e.Singer, Singer, v => Singer = v);
        Set(StatusText(e, now, graceSeconds), Status, v => Status = v);
        Set(e.State == EntryState.Waiting ? Visibility.Visible : Visibility.Collapsed, AddNowVisibility, v => AddNowVisibility = v, nameof(AddNowVisibility));
        Set(e.State is EntryState.Waiting or EntryState.Held || (e.State == EntryState.Added && !e.RemovePending)
            ? Visibility.Visible : Visibility.Collapsed, SkipVisibility, v => SkipVisibility = v, nameof(SkipVisibility));
    }

    private static string StatusText(RequestEntry e, DateTimeOffset now, int graceSeconds)
    {
        string With(string text) => string.IsNullOrEmpty(e.Note) ? text : $"{text}: {e.Note}";
        return e.State switch
        {
            EntryState.Waiting when !e.SkipGrace && e.FirstSeen.AddSeconds(graceSeconds) > now =>
                $"Adding in {(int)Math.Ceiling((e.FirstSeen.AddSeconds(graceSeconds) - now).TotalSeconds)} s",
            EntryState.Waiting => "Adding...",
            EntryState.Held => With("Waiting"),
            EntryState.Added when e.RemovePending => "Taking out...",
            EntryState.Added => "Queued",
            EntryState.Playing => "Playing now",
            EntryState.Done => With("Played"),
            EntryState.Vetoed => With("Vetoed"),
            EntryState.Removed => With("Taken out"),
            EntryState.Unmatched => With("No match"),
            EntryState.Ignored => With("Ignored"),
            EntryState.Failed => With("Failed"),
            _ => e.State.ToString(),
        };
    }

    private void Set<T>(T value, T current, Action<T> assign, [CallerArgumentExpression(nameof(current))] string name = "")
    {
        if (EqualityComparer<T>.Default.Equals(value, current)) return;
        assign(value);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
