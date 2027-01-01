using System.Diagnostics;
using Parcel.Core;
using Xunit;

namespace Parcel.Tests;

public sealed class PartsTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("parcel-parts-").FullName;

    [Fact]
    public void Hosts_come_from_the_ssh_settings()
    {
        File.WriteAllText(Path.Combine(folder, "config"), """
            # my servers
            Host home nas
              HostName 10.0.0.5
              Port 2222
              User kim
              IdentityFile ~/.ssh/id_home
            Host *.example.com
              User nobody
            Host work
              HostName=work.example.com
            Match host x
              User y
            """);
        var hosts = KeyFiles.Hosts(folder);
        Assert.Equal(["home", "nas", "work"], hosts.Select(h => h.Name));
        Assert.Equal(("10.0.0.5", 2222, "kim"), (hosts[0].Host, hosts[0].Port, hosts[0].User));
        Assert.EndsWith("id_home", hosts[0].KeyFile);
        Assert.False(hosts[0].KeyFile.StartsWith('~'));
        Assert.Equal(("work.example.com", 22, ""), (hosts[2].Host, hosts[2].Port, hosts[2].User));
        Assert.Empty(KeyFiles.Hosts(Path.Combine(folder, "none")));
    }

    [Fact]
    public void A_new_key_never_replaces_an_old_one_and_ssh_can_read_it()
    {
        var (first, second) = (KeyFiles.Create(folder), KeyFiles.Create(folder));
        Assert.NotEqual(first, second);
        Assert.Equal(2, Directory.GetFiles(folder, "*.pub").Length);
        using var process = Process.Start(new ProcessStartInfo("ssh-keygen", ["-y", "-f", first]) { RedirectStandardOutput = true })!;
        var shown = process.StandardOutput.ReadToEnd().Trim();
        Assert.StartsWith(string.Join(' ', shown.Split(' ')[..2]), KeyFiles.PublicKey(first));
    }

    [Fact]
    public void Settings_survive_and_broken_ones_are_kept()
    {
        var path = Path.Combine(folder, "settings.json");
        var settings = new Settings { Servers = { new Server { Name = "집", Host = "h", Drives = { new Drive { Letter = "X", Folder = "/사진" } } } } };
        SettingsFile.Save(path, settings);
        Assert.Equal("/사진", SettingsFile.Load(path).Drives.Single().Drive.Folder);
        // What 0.2.0 let users choose is left behind, and the servers stay.
        File.WriteAllText(path, File.ReadAllText(path).Replace("{\n  \"servers\"", "{\n  \"cacheGigabytes\": 100, \"listSeconds\": 86400,\n  \"servers\"").Replace("{\r\n  \"servers\"", "{\n  \"cacheGigabytes\": 100, \"listSeconds\": 86400,\n  \"servers\""));
        Assert.Contains("86400", File.ReadAllText(path));
        Assert.Single(SettingsFile.Load(path).Drives);
        // What was the time until the connection closed is now the time until it is turned off: not within seconds.
        foreach (var (before, after) in new[] { (20, 600), (0, 0), (3600, 3600) })
        {
            File.WriteAllText(path, $$"""{"idleSeconds":{{before}}}""");
            Assert.Equal(after, SettingsFile.Load(path).IdleSeconds);
        }
        File.WriteAllText(path, "{ no");
        Assert.Empty(SettingsFile.Load(path).Servers);
        Assert.Equal("{ no", File.ReadAllText(path + ".broken"));
        Assert.Equal("암호", Secret.Reveal(Secret.Protect("암호")));
        Assert.Null(Secret.Reveal("not base64!"));
    }

    [Fact]
    public void Every_drive_has_its_own_share_name()
    {
        var server = new Server { Name = "집/서버", Host = "h", Drives = { new Drive { Letter = "X", Folder = "/data/사진/" }, new Drive { Letter = "Y", Name = "사진" }, new Drive { Letter = "Z" } } };
        var settings = new Settings { Servers = { server } };
        Assert.Equal([@"\\집-서버\사진 X", @"\\집-서버\사진 Y", @"\\집-서버\홈"], server.Drives.Select(d => DriveMount.Share(settings, server, d)));
    }

    public void Dispose() => Directory.Delete(folder, true);
}
