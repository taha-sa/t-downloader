namespace TDownloader.Host.Tests;

public class HostThrottleTests
{
    [Fact]
    public void ShouldLaunchApp_RespectsThrottleWhenRunning_AndRelaunchesWhenExited()
    {
        var now = DateTime.UtcNow;
        var throttle = TimeSpan.FromSeconds(5);

        // Süre dolmadı ve uygulama çalışıyor -> yeniden başlatma.
        Assert.False(HostRunner.ShouldLaunchApp(now.AddSeconds(-2), now, throttle, () => true));
        // Süre dolmadı ama uygulama kapandı -> hemen yeniden başlat!
        Assert.True(HostRunner.ShouldLaunchApp(now.AddSeconds(-2), now, throttle, () => false));
        // Süre doldu ve uygulama çalışıyor -> başlatma denemesi yapılabilir.
        Assert.True(HostRunner.ShouldLaunchApp(now.AddSeconds(-6), now, throttle, () => true));
    }
}
