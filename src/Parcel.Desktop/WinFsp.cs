using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace Parcel.Desktop;

/// <summary>The driver that lets a program be a drive. It is the one part that needs an administrator, once.</summary>
static class WinFsp
{
    public static bool Installed
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return true;
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry32);
            using var key = machine.OpenSubKey(@"SOFTWARE\WinFsp");
            return key?.GetValue("InstallDir") is string folder && File.Exists(Path.Combine(folder, "bin", "winfsp-x64.dll"));
        }
    }

    const string Source = "https://github.com/winfsp/winfsp/releases/download/v2.2/winfsp-2.2.26323.msi";
    const string Sha256 = "36ce01f9eedbbe6842b7fb4bedc79d7d4f71983e8aceb6877b46a07b331c7e19";

    /// <summary>Gets the installer from its makers and runs it, if it is exactly the known one. Null when it worked.</summary>
    public static async Task<string?> InstallAsync(string folder)
    {
        var file = Path.Combine(folder, "winfsp.msi");
        try
        {
            Directory.CreateDirectory(folder);
            using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Parcel");
            var installer = await http.GetByteArrayAsync(Source);
            if (!Convert.ToHexString(SHA256.HashData(installer)).Equals(Sha256, StringComparison.OrdinalIgnoreCase)) return "받은 WinFsp가 알려진 것과 달라서 설치하지 않았습니다.";
            await File.WriteAllBytesAsync(file, installer);
            using var running = Process.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{file}\" /passive /norestart") { UseShellExecute = true, Verb = "runas" })!;
            await running.WaitForExitAsync();
            return Installed ? null : $"WinFsp를 설치하지 못했습니다 (오류 {running.ExitCode}).";
        }
        catch (System.ComponentModel.Win32Exception e) when (e.NativeErrorCode == 1223) { return "관리자 확인을 취소해서 설치하지 않았습니다."; }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return "WinFsp를 내려받지 못했습니다. 인터넷 연결을 확인하세요."; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return "WinFsp를 설치하지 못했습니다. " + e.Message; }
        finally { try { File.Delete(file); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }
}
