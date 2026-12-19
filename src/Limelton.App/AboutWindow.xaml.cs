using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using Limelton.Core;

namespace Limelton.App;

public partial class AboutWindow : Window
{
    private readonly App _app;

    public AboutWindow(App app)
    {
        _app = app;
        InitializeComponent();

        var asm = Assembly.GetExecutingAssembly();
        DescriptionText.Text = asm.GetCustomAttribute<AssemblyDescriptionAttribute>()?.Description ?? "";
        CopyrightText.Text = asm.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright ?? "";
        VersionText.Text = $"Version {Version}" + (Build is { } b ? $" (build {b})" : "") +
                           $" · {asm.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company}";
        DetailsText.Text = Details();
    }

    /// <summary>Product version, e.g. 0.9.0.</summary>
    public static string Version =>
        Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0";

    /// <summary>Short source revision, if the build recorded one (InformationalVersion "0.9.0+abc1234...").</summary>
    private static string? Build
    {
        get
        {
            var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var plus = info?.IndexOf('+') ?? -1;
            return plus < 0 ? null : info![(plus + 1)..][..Math.Min(7, info.Length - plus - 1)];
        }
    }

    private string Details()
    {
        var status = _app.LastStatus;
        return string.Join(Environment.NewLine,
            $"Limelton {Version}{(Build is { } b ? " (" + b + ")" : "")}",
            $"Program: {Environment.ProcessPath}",
            $"Data: {App.DataDir}",
            $".NET {Environment.Version} · {RuntimeInformation.OSDescription} · {RuntimeInformation.ProcessArchitecture}",
            $"LimeDJ: {status?.LimeDjText ?? "-"} · AbleSet: {status?.AbleSetText ?? "-"}",
            $"AbleSet address: {_app.Settings.AbleSetUrl}",
            $"LimeDJ client: {LimeDjClient.UserAgent}");
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(DetailsText.Text);
            CopyButton.Content = "Copied";
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Another program is holding the clipboard.
            CopyButton.Content = "Clipboard busy; try again";
        }
    }

    private void DataFolder_Click(object sender, RoutedEventArgs e) =>
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{App.DataDir}\"") { UseShellExecute = true });

    private void Help_Click(object sender, RoutedEventArgs e) => _app.OpenHelp();

    public const string SupportEmail = "bdni.consulting@gmail.com";

    private void Email_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo($"mailto:{SupportEmail}?subject=Limelton%20{Version}%20problem%20report") { UseShellExecute = true });
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // No email program set up: copy the address instead.
            try { Clipboard.SetText(SupportEmail); } catch (System.Runtime.InteropServices.ExternalException) { }
            MessageBox.Show(this, $"No email program is set up on this computer.\n{SupportEmail} was copied to the clipboard.",
                "Limelton", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }
}
