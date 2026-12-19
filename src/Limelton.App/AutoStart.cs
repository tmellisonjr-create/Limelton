using Microsoft.Win32;

namespace Limelton.App;

/// <summary>
/// "Start Limelton when Windows starts": a per-user entry under the registry's Run key.
/// Windows starts Limelton at sign-in; it then waits for LimeDJ and AbleSet like any other start.
/// </summary>
internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Limelton";

    private static string Command => $"\"{Environment.ProcessPath}\"";

    /// <summary>On only if the entry exists and points at this copy of Limelton.</summary>
    public static bool IsEnabled
    {
        get
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string value
                   && string.Equals(value, Command, StringComparison.OrdinalIgnoreCase);
        }
    }

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (enabled) key.SetValue(ValueName, Command);
            else if (key.GetValue(ValueName) is not null) key.DeleteValue(ValueName);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or System.IO.IOException)
        {
            throw new InvalidOperationException($"Couldn't change Windows startup: {ex.Message}", ex);
        }
    }
}
