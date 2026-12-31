using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Parcel.Core;

public sealed class Settings
{
    public List<Server> Servers { get; set; } = [];
    /// <summary>How much of this PC's disk one drive may use for files it has read.</summary>
    public int CacheGigabytes { get; set; } = 10;
    /// <summary>How long a folder listing is believed before the server is asked again.</summary>
    public int ListSeconds { get; set; } = 60;

    [JsonIgnore] public IEnumerable<(Server Server, Drive Drive)> Drives => Servers.SelectMany(s => s.Drives.Select(d => (s, d)));
}

public sealed class Server
{
    public string Id { get; set; } = NewId();
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";
    public string KeyFile { get; set; } = "";
    /// <summary>Passphrase of the key file, readable only by this Windows account.</summary>
    public string? Passphrase { get; set; }
    /// <summary>Keys the server showed when it was added: "algorithm base64", separated by commas.</summary>
    public string HostKeys { get; set; } = "";
    public List<Drive> Drives { get; set; } = [];

    [JsonIgnore] public string Address => $"{User}@{Host}{(Port == 22 ? "" : $":{Port}")}";
    [JsonIgnore] public string Title => Name.Length > 0 ? Name : Host;

    internal static string NewId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
}

public sealed class Drive
{
    public string Id { get; set; } = Server.NewId();
    /// <summary>X, without the colon.</summary>
    public string Letter { get; set; } = "";
    public string Name { get; set; } = "";
    /// <summary>Folder on the server. Empty: the home folder.</summary>
    public string Folder { get; set; } = "";
    public bool On { get; set; } = true;
}

[JsonSerializable(typeof(Settings))]
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
partial class SettingsJson : JsonSerializerContext;

/// <summary>Where Parcel keeps its things. PARCEL_HOME puts everything in one folder, for tests.</summary>
public sealed class Places
{
    public string Settings { get; }
    public string Work { get; }
    public string Tools => Path.Combine(Work, "tools");
    public string Cache => Path.Combine(Work, "cache");
    public string Configs => Path.Combine(Work, "run");

    public Places(string? home = null)
    {
        home ??= Environment.GetEnvironmentVariable("PARCEL_HOME");
        if (!string.IsNullOrEmpty(home)) (Settings, Work) = (Path.Combine(home, "settings.json"), home);
        else
        {
            Settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "Parcel", "settings.json");
            Work = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Parcel");
        }
    }
}

public static class SettingsFile
{
    public static Settings Load(string path)
    {
        if (!File.Exists(path)) return new Settings();
        try { return JsonSerializer.Deserialize(File.ReadAllBytes(path), SettingsJson.Default.Settings) ?? new Settings(); }
        catch (JsonException)
        {
            // Unreadable: start over, but keep what was there.
            File.Copy(path, path + ".broken", overwrite: true);
            return new Settings();
        }
    }

    public static void Save(string path, Settings settings)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var fresh = path + ".new";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(fresh, options))
        {
            JsonSerializer.Serialize(stream, settings, SettingsJson.Default.Settings);
            stream.Flush(flushToDisk: true);
        }
        File.Move(fresh, path, overwrite: true);
    }
}

/// <summary>Passphrases are stored so that only this Windows account can read them (DPAPI).</summary>
public static class Secret
{
    public static string Protect(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToBase64String(OperatingSystem.IsWindows() ? ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser) : bytes);
    }

    /// <summary>Null when it cannot be read, as after the settings moved to another PC.</summary>
    public static string? Reveal(string? stored)
    {
        if (string.IsNullOrEmpty(stored)) return null;
        try
        {
            var bytes = Convert.FromBase64String(stored);
            return Encoding.UTF8.GetString(OperatingSystem.IsWindows() ? ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser) : bytes);
        }
        catch (Exception e) when (e is CryptographicException or FormatException) { return null; }
    }
}
