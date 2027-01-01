using System.Security.Cryptography;
using System.Text.Json;

namespace Parcel.Core;

/// <summary>Connects the way a drive will, so what works here works there.</summary>
public sealed class ServerCheck(Rclone rclone, string folder)
{
    /// <summary>
    /// The folders and files in <paramref name="path"/> on the server. A server without known host keys is asked for them,
    /// and they are put into <paramref name="server"/>; one with known keys has to show the same again.
    /// </summary>
    public async Task<(List<string> Folders, List<string> Files, Trouble? Trouble)> ListAsync(Server server, string path = "", CancellationToken ct = default)
    {
        if (KeyFiles.Problem(server.KeyFile) is { } problem) return ([], [], problem);
        const string remote = "parcel-check";
        var config = Path.Combine(folder, $"check-{Server.NewId()}.conf");
        try
        {
            var environment = await rclone.WriteConfigAsync(config, remote, server, ct: ct);
            List<string> arguments = ["--config", config, "lsjson", $"{remote}:{path}", "--no-modtime", "--no-mimetype", "--retries", "1", "--low-level-retries", "1", "--contimeout", "10s", "--timeout", "30s"];
            if (server.HostKeys.Length == 0) arguments.Add("--sftp-pin-host-key");
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(45));
            (int Code, string Output, string Errors) result;
            try { result = await rclone.RunAsync(arguments, environment, ct: limit.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return ([], [], Trouble.Explain("i/o timeout")); }
            if (result.Code != 0) return ([], [], Trouble.Explain(result.Errors));

            if (server.HostKeys.Length == 0)
            {
                var shown = await rclone.RunAsync(["--config", config, "config", "dump"], environment, ct: ct);
                using var dump = JsonDocument.Parse(shown.Output);
                server.HostKeys = dump.RootElement.GetProperty(remote).TryGetProperty("host_keys", out var keys) ? keys.GetString() ?? "" : "";
                if (server.HostKeys.Length == 0) return ([], [], new Trouble(TroubleKind.Other, "서버의 열쇠를 받지 못했습니다."));
            }
            using var list = JsonDocument.Parse(result.Output);
            List<string> Names(bool folders) => [.. list.RootElement.EnumerateArray().Where(e => e.GetProperty("IsDir").GetBoolean() == folders).Select(e => e.GetProperty("Name").GetString()!)
                .OrderBy(n => n.StartsWith('.')).ThenBy(n => n, StringComparer.CurrentCultureIgnoreCase)];
            return (Names(true), Names(false), null);
        }
        finally { File.Delete(config); }
    }

    /// <summary>The form ssh shows: "ED25519 SHA256:…".</summary>
    public static string Fingerprint(string hostKeys)
    {
        var parts = hostKeys.Split(',')[0].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return "";
        try
        {
            var name = parts[0].Replace("ssh-", "").Replace("ecdsa-sha2-nistp", "ECDSA ").ToUpperInvariant();
            return $"{name} SHA256:{Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(parts[1]))).TrimEnd('=')}";
        }
        catch (FormatException) { return ""; }
    }
}
