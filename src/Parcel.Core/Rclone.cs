using System.Diagnostics;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace Parcel.Core;

/// <summary>The rclone program, which speaks SFTP and shows it as a drive. It is used unchanged.</summary>
public sealed class Rclone(string exe)
{
    public const string Version = "1.76.1";
    public string Exe => exe;

    /// <summary>Unpacks the rclone that came with the app, once per version.</summary>
    public static Rclone Unpack(Stream zip, string folder, TimeSpan? idle = null)
    {
        var name = OperatingSystem.IsWindows() ? "rclone.exe" : "rclone";
        var target = Path.Combine(folder, $"rclone-{Version}", name);
        using var archive = new ZipArchive(zip, ZipArchiveMode.Read);
        var entry = archive.Entries.First(e => e.Name == name);
        if (!File.Exists(target) || new FileInfo(target).Length != entry.Length)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            var part = target + ".part";
            entry.ExtractToFile(part, overwrite: true);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(part, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            File.Move(part, target, overwrite: true);
        }
        foreach (var old in Directory.GetDirectories(folder, "rclone-*").Where(d => d != Path.GetDirectoryName(target)))
            try { Directory.Delete(old, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* still running: next time */ }
        return idle is { } time ? new Rclone(target) { IdleTimeout = time } : new Rclone(target);
    }

    public ProcessStartInfo Start(IEnumerable<string> arguments, IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo(exe, arguments)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            // Not the code page of Windows, which would spoil a passphrase or a folder name in Korean.
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        // Options the user has set for an rclone of their own must not reach this one.
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("RCLONE_", StringComparison.OrdinalIgnoreCase)).ToList()) start.Environment.Remove(name);
        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) start.Environment[name] = value;
        return start;
    }

    public async Task<(int Code, string Output, string Errors)> RunAsync(IEnumerable<string> arguments, IReadOnlyDictionary<string, string>? environment = null, string? input = null, CancellationToken ct = default)
    {
        using var process = Process.Start(Start(arguments, environment))!;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            if (input is not null) await process.StandardInput.WriteAsync(input.AsMemory(), ct);
            process.StandardInput.Close();
            await process.WaitForExitAsync(ct);
            return (process.ExitCode, await output, await errors);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(); } catch (InvalidOperationException) { }
            throw;
        }
    }

    /// <summary>
    /// Writes the server as a remote called <paramref name="remote"/> and returns the environment that opens the file.
    /// The passphrase has to be inside this file. Given from outside, rclone adds a random suffix to the remote's name,
    /// and with it to the cache folder, so that files waiting for upload are never found again. A file with a passphrase is
    /// encrypted under a password that is made anew each time and never stored.
    /// </summary>
    public async Task<Dictionary<string, string>> WriteConfigAsync(string path, string remote, Server server, CancellationToken ct = default)
    {
        var lines = new List<string>
        {
            $"[{remote}]", "type = sftp",
            $"host = {Clean(server.Host)}", $"port = {server.Port}", $"user = {Clean(server.User)}", $"key_file = {Clean(server.KeyFile)}",
            // No commands are run on the server: checksums would make it read whole files from its disk.
            "shell_type = none", "disable_hashcheck = true",
            $"idle_timeout = {(int)IdleTimeout.TotalSeconds}s",
        };
        if (server.HostKeys.Length > 0) lines.Add($"host_keys = {Clean(server.HostKeys)}");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, string.Join('\n', lines) + "\n", ct);
        var environment = new Dictionary<string, string>();
        if (Secret.Reveal(server.Passphrase) is not { Length: > 0 } passphrase) return environment;

        environment["RCLONE_CONFIG_PASS"] = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var hidden = await RunAsync(["obscure", "-"], input: passphrase, ct: ct);
        var password = environment["RCLONE_CONFIG_PASS"];
        var encrypted = await RunAsync(["--config", path, "config", "encryption", "set"], input: $"{password}\n{password}\n", ct: ct);
        if (encrypted.Code != 0) throw new InvalidOperationException("설정 파일을 암호화하지 못했습니다: " + encrypted.Errors.Trim());
        // After "--", because one hidden passphrase in 64 starts with "-" and would be taken for an option.
        var set = await RunAsync(["--config", path, "config", "update", "--no-obscure", "--non-interactive", "--no-output", "--", remote, "key_file_pass", hidden.Output.Trim()], environment, ct: ct);
        if (set.Code != 0) throw new InvalidOperationException("키 암호를 설정에 넣지 못했습니다: " + set.Errors.Trim());
        return environment;
    }

    /// <summary>The connection closes itself after this long without use, and opens again when it is needed.</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(20);

    static string Clean(string value) => new([.. value.Trim().Where(c => !char.IsControl(c))]);
}
