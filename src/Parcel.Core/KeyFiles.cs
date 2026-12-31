using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Parcel.Core;

/// <summary>Private keys on this PC, and hosts from the user's SSH settings.</summary>
public static class KeyFiles
{
    public static string SshFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");

    /// <summary>Private keys in the .ssh folder, the usual ones first.</summary>
    public static List<string> Find(string? folder = null)
    {
        folder ??= SshFolder;
        if (!Directory.Exists(folder)) return [];
        return [.. Directory.GetFiles(folder).Where(f => Head(f).StartsWith("-----BEGIN ") && Head(f).Contains("PRIVATE KEY"))
            .OrderByDescending(f => Path.GetFileName(f) == "id_ed25519").ThenByDescending(f => Path.GetFileName(f).StartsWith("id_")).ThenBy(f => f)];
    }

    static string Head(string file)
    {
        try
        {
            using var reader = new StreamReader(file);
            var buffer = new char[64];
            return new string(buffer, 0, reader.ReadBlock(buffer));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return ""; }
    }

    public static Trouble? Problem(string file)
    {
        if (file.Length == 0) return new Trouble(TroubleKind.KeyFile, "비밀키 파일을 고르세요.");
        if (!File.Exists(file)) return new Trouble(TroubleKind.KeyFile, "비밀키 파일이 그 자리에 없습니다.");
        var head = Head(file);
        if (head.StartsWith("PuTTY-User-Key-File")) return Trouble.Explain("failed to parse private key file");
        if (head.StartsWith("ssh-") || head.StartsWith("ecdsa-")) return new Trouble(TroubleKind.KeyFile, "이것은 공개키(.pub)입니다. 이름에 .pub이 없는 파일을 고르세요.");
        return null;
    }

    /// <summary>The line for the server's authorized_keys, or null when there is no .pub file beside the key.</summary>
    public static string? PublicKey(string file)
    {
        try { return File.Exists(file + ".pub") ? File.ReadAllText(file + ".pub").Trim() : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Makes a key pair (ECDSA P-256, which every SSH server takes) and returns the private key's path.</summary>
    public static string Create(string? folder = null)
    {
        folder ??= SshFolder;
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var path = Path.Combine(folder, "parcel_ecdsa");
        for (var i = 2; File.Exists(path) || File.Exists(path + ".pub"); i++) path = Path.Combine(folder, $"parcel_ecdsa_{i}");

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var writer = new StreamWriter(path, options)) writer.Write(key.ExportECPrivateKeyPem() + "\n");
        File.WriteAllText(path + ".pub", $"{Line(key)} parcel@{Environment.MachineName}\n");
        return path;
    }

    static string Line(ECDsa key)
    {
        var point = key.ExportParameters(false).Q;
        using var blob = new MemoryStream();
        void Put(byte[] part)
        {
            var size = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(size, part.Length);
            blob.Write(size);
            blob.Write(part);
        }
        Put(Encoding.ASCII.GetBytes("ecdsa-sha2-nistp256"));
        Put(Encoding.ASCII.GetBytes("nistp256"));
        Put([4, .. point.X!, .. point.Y!]);
        return "ecdsa-sha2-nistp256 " + Convert.ToBase64String(blob.ToArray());
    }

    public sealed record KnownHost(string Name, string Host, int Port, string User, string KeyFile);

    /// <summary>Servers from ~/.ssh/config. Only what a form can be filled with; patterns are left out.</summary>
    public static List<KnownHost> Hosts(string? folder = null)
    {
        folder ??= SshFolder;
        string[] lines;
        try { lines = File.ReadAllLines(Path.Combine(folder, "config")); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }

        var hosts = new List<KnownHost>();
        List<string> names = [];
        Dictionary<string, string> values = [];
        void Close()
        {
            foreach (var name in names.Where(n => n.IndexOfAny(['*', '?', '!']) < 0))
            {
                var key = values.GetValueOrDefault("identityfile", "").Trim('"');
                if (key.StartsWith("~/") || key.StartsWith(@"~\")) key = Path.Combine(Path.GetDirectoryName(folder)!, key[2..].Replace('/', Path.DirectorySeparatorChar));
                hosts.Add(new KnownHost(name, values.GetValueOrDefault("hostname", name), int.TryParse(values.GetValueOrDefault("port"), out var port) ? port : 22, values.GetValueOrDefault("user", ""), key));
            }
            (names, values) = ([], []);
        }
        foreach (var line in lines.Select(l => l.Trim()).Where(l => l.Length > 0 && l[0] != '#'))
        {
            var at = line.IndexOfAny([' ', '\t', '=']);
            if (at < 0) continue;
            var (word, rest) = (line[..at].ToLowerInvariant(), line[at..].Trim(' ', '\t', '='));
            if (word is "host" or "match")
            {
                Close();
                if (word == "host") names = [.. rest.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries)];
            }
            else values.TryAdd(word, rest);
        }
        Close();
        return hosts;
    }
}
