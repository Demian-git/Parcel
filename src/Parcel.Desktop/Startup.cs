using System.Runtime.Versioning;
using Microsoft.Win32;

namespace Parcel.Desktop;

/// <summary>Start with Windows, for this user only: the drives are there after signing in.</summary>
[SupportedOSPlatform("windows")]
static class Startup
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Run", Name = "Parcel";

    public static bool IsOn
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(Key); return key?.GetValue(Name) is not null; }
    }

    public static void Set(bool on, string? exe = null)
    {
        using var key = Registry.CurrentUser.CreateSubKey(Key);
        if (on) key.SetValue(Name, $"\"{exe ?? Environment.ProcessPath}\" {App.TrayArgument}");
        else key.DeleteValue(Name, throwOnMissingValue: false);
    }
}
