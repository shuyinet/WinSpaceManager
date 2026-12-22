using SysMgr.App.ViewModels;
using Xunit;

namespace SysMgr.App.Tests;

public class DashboardDiskTests
{
    [Fact]
    public void ReadErrorSuppressesEvenPreviouslyKnownCapacity()
    {
        var disk = new DashboardDisk("E:\\", 512, 332, "无法读取容量");
        Assert.Equal(0, disk.UsedPercent);
        Assert.Equal("—", disk.PercentText);
        Assert.Equal("容量未知", disk.FreeText);
        Assert.Equal("无法读取容量", disk.CapacityText);
    }

    [Fact]
    public void KnownCapacityUsesMeasuredFraction()
    {
        var disk = new DashboardDisk("C:\\", 256, 60, null);
        Assert.Equal(76.5625, disk.UsedPercent);
        Assert.Equal("77%", disk.PercentText);
    }
}
