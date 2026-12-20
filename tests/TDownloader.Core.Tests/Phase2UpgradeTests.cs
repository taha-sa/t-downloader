using System.Security.Cryptography;
using TDownloader.Core.Downloads;
using TDownloader.Core.Util;

namespace TDownloader.Core.Tests;

public sealed class Phase2UpgradeTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "tdl-p2-" + Guid.NewGuid().ToString("N"));

    public Phase2UpgradeTests() { Directory.CreateDirectory(_tmp); }
    public void Dispose() { try { Directory.Delete(_tmp, true); } catch { } }

    private static string Sha(byte[] b) => Convert.ToHexString(SHA256.HashData(b));

    [Fact]
    public async Task ProbeStreamReuse_CompletesInSingleHttpRequest()
    {
        using var srv = new TestHttpServer(TestHttpServer.RandomData(512 * 1024));
        var item = new DownloadItem
        {
            Url = srv.Url,
            FileName = "single.bin",
            SavePath = Path.Combine(_tmp, "save", "single.bin")
        };
        var opts = new EngineOptions { Connections = 1, MinSplitSize = 256 * 1024 };
        using var engine = new DownloadEngine(item, Path.Combine(_tmp, "DwnlData"), opts);

        var status = await engine.RunAsync();

        Assert.Equal(DownloadStatus.Completed, status);
        Assert.Equal(1, srv.RequestCount);
        Assert.Equal(Sha(srv.Data), Sha(File.ReadAllBytes(item.SavePath)));
    }

    [Fact]
    public async Task RefreshedUrl_ResumesExistingPartialFile_MatchingSha256()
    {
        var data = TestHttpServer.RandomData(2 * 1024 * 1024 + 37);
        using var srv1 = new TestHttpServer(data) { ChunkDelayMs = _ => 10 };
        using var srv2 = new TestHttpServer(data);
        var item = new DownloadItem
        {
            Url = srv1.Url,
            FileName = "resume.bin",
            SavePath = Path.Combine(_tmp, "save", "resume.bin")
        };
        var opts = new EngineOptions
        {
            Connections = 2,
            MinSplitSize = 128 * 1024,
            StateSaveInterval = TimeSpan.FromMilliseconds(50),
            ProgressInterval = TimeSpan.FromMilliseconds(50)
        };

        using var e1 = new DownloadEngine(item, Path.Combine(_tmp, "DwnlData"), opts);
        var run1 = e1.RunAsync();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (item.Downloaded < 256 * 1024 && sw.Elapsed < TimeSpan.FromSeconds(15))
            await Task.Delay(15);
        e1.Pause();
        Assert.Equal(DownloadStatus.Paused, await run1);
        long partialBytes = item.Downloaded;
        Assert.InRange(partialBytes, 1, data.Length - 1);

        // Süresi dolmuş URL yerine yeni URL'ye geç; aynı boyut & Range desteğiyle devam etmeli.
        item.Url = srv2.Url;
        using var e2 = new DownloadEngine(item, Path.Combine(_tmp, "DwnlData"), opts);
        Assert.Equal(DownloadStatus.Completed, await e2.RunAsync());
        Assert.Equal(Sha(data), Sha(File.ReadAllBytes(item.SavePath)));
    }

    [Fact]
    public void BatchUrlExpander_ExpandsNumericAlphaAndMultiLinePatterns()
    {
        var num = BatchUrlExpander.Expand("https://host.test/file_[01-03].zip");
        Assert.Equal(new[]
        {
            "https://host.test/file_01.zip",
            "https://host.test/file_02.zip",
            "https://host.test/file_03.zip"
        }, num);

        var alpha = BatchUrlExpander.Expand("https://host.test/part_[a-c].bin");
        Assert.Equal(new[]
        {
            "https://host.test/part_a.bin",
            "https://host.test/part_b.bin",
            "https://host.test/part_c.bin"
        }, alpha);

        var multi = BatchUrlExpander.ExpandLines("# comment\nhttps://host.test/x_[1-2].iso\nnot-a-url\nhttps://host.test/x_1.iso");
        Assert.Equal(new[]
        {
            "https://host.test/x_1.iso",
            "https://host.test/x_2.iso"
        }, multi);
    }
}
