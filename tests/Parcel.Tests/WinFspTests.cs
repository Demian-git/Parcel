using Parcel.Desktop;
using Xunit;

namespace Parcel.Tests;

public sealed class WinFspTests
{
    [Fact]
    public async Task The_app_installs_WinFsp()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("PARCEL_INSTALL_WINFSP") == "1", "Only where it may be installed.");
        Assert.False(WinFsp.Installed);
        var folder = Directory.CreateTempSubdirectory("parcel-winfsp-").FullName;
        Assert.Null(await WinFsp.InstallAsync(folder));
        Assert.True(WinFsp.Installed);
        Assert.Empty(Directory.GetFiles(folder));
    }
}
