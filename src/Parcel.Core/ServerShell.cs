using System.Net.Sockets;
using System.Text;
using Parcel.Core.Rooms;

namespace Parcel.Core;

/// <summary>
/// For what SFTP cannot tell: asks the server's own shell, over a connection that is there for one question.
/// Only when the user wants to know, and nothing is put on the server.
/// </summary>
static class ServerShell
{
    /// <param name="failed">Makes the answer out of what went wrong.</param>
    public static async Task<T> AskAsync<T>(Server server, int seconds, Func<SshLink, CancellationToken, Task<T>> ask, Func<Trouble, T> failed, CancellationToken ct)
    {
        if (KeyFiles.Problem(server.KeyFile) is { } problem) return failed(problem);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            using var link = await SshLink.OpenAsync(server.Host, server.Port, server.User, RoomHost.Load(server.KeyFile, Secret.Reveal(server.Passphrase)), server.HostKeys, 0, limit.Token);
            return await ask(link, limit.Token);
        }
        catch (RefusedException e) { return failed(new Trouble(TroubleKind.KeyRefused, e.Message)); }
        catch (InvalidOperationException e) { return failed(new Trouble(TroubleKind.KeyFile, e.Message)); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return failed(new Trouble(TroubleKind.Unreachable, "서버가 너무 오래 대답하지 않습니다.")); }
        catch (Exception e) when (e is IOException or SocketException) { return failed(new Trouble(TroubleKind.Unreachable, "서버에 연결하지 못했습니다.", e.Message)); }
    }

    /// <summary>What the script says, or null where no commands can be run. It goes in as input, so that it does not matter which shell the user has.</summary>
    public static async Task<string[]?> LinesAsync(this SshLink link, string script, CancellationToken ct)
    {
        const string sign = "PARCEL-HERE";
        var (_, said, _) = await link.AskAsync("sh -s", Encoding.UTF8.GetBytes($"echo {sign}\n{script.ReplaceLineEndings("\n")}\n"), ct);
        var lines = said.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        // A shell may greet first.
        return Array.IndexOf(lines, sign) is >= 0 and var at ? lines[(at + 1)..] : null;
    }
}
