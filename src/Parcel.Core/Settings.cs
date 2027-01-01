using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Parcel.Core;

public sealed class Settings
{
    public List<Server> Servers { get; set; } = [];
    public Rooms.RoomSettings Room { get; set; } = new();
    /// <summary>A drive or port that nobody uses for this long is turned off. Zero: never.</summary>
    public int IdleSeconds { get; set; } = 30 * 60;
    /// <summary>Long before that its connection is closed, and made again when it is needed. Only tests have another time.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? RestSeconds { get; set; }
    [JsonIgnore] public int Rest => RestSeconds ?? 5 * 60;
    /// <summary>The limit for drives turned on from the tray, whatever the setting says.</summary>
    [JsonIgnore] public int TraySeconds { get; set; } = 10 * 60;
    /// <summary>The shortest limit there is to choose: a good deal longer than the rest.</summary>
    public const int Shortest = 10 * 60;
    public int LimitOf(Drive drive) => drive.FromTray ? TraySeconds : IdleSeconds;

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
    public List<Forward> Forwards { get; set; } = [];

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
    /// <summary>It was turned on from the tray, also when Parcel started again since.</summary>
    public bool FromTray { get; set; }
}

[JsonSerializable(typeof(Settings))]
[JsonSourceGenerationOptions(WriteIndented = true, PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
partial class SettingsJson : JsonSerializerContext;

/// <summary>Where Parcel keeps its things. PARCEL_HOME puts everything in one folder, for tests.</summary>
public sealed partial class Places
{
    public string Settings { get; }
    public string Work { get; }
    public string Tools => Path.Combine(Work, "tools");
    public string Cache => Path.Combine(Work, "cache");
    public string Configs => Path.Combine(Work, "run");
    /// <summary>Where files from rooms go.</summary>
    public string Downloads { get; }

    public Places(string? home = null)
    {
        home ??= Environment.GetEnvironmentVariable("PARCEL_HOME");
        if (!string.IsNullOrEmpty(home)) (Settings, Work, Downloads) = (Path.Combine(home, "settings.json"), home, Path.Combine(home, "downloads"));
        else
        {
            Settings = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.Create), "Parcel", "settings.json");
            Work = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "Parcel");
            Downloads = OperatingSystem.IsWindows() && SHGetKnownFolderPath(new Guid("374DE290-123F-4565-9164-39C4925E467B"), 0, 0, out var moved) == 0
                ? moved : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        }
    }

    /// <summary>People move their Downloads folder to another disk.</summary>
    [LibraryImport("shell32.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int SHGetKnownFolderPath(in Guid id, uint flags, nint token, out string path);
}

public static class SettingsFile
{
    public static Settings Load(string path)
    {
        if (!File.Exists(path)) return new Settings();
        try
        {
            var settings = JsonSerializer.Deserialize(File.ReadAllBytes(path), SettingsJson.Default.Settings) ?? new Settings();
            // Up to 0.6.0 it was the time until the connection closed, and could be very short.
            if (settings.IdleSeconds is > 0 and < Settings.Shortest) settings.IdleSeconds = Settings.Shortest;
            return settings;
        }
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
