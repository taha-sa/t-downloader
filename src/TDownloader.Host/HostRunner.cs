using TDownloader.Core.Localization;
using System.Diagnostics;
using System.Text;
using TDownloader.Core.Ipc;

namespace TDownloader.Host;

public sealed record HostOptions(
    string PipeName,
    string AppExePath,
    TimeSpan AppStartTimeout,
    TimeSpan RetryCooldown,
    string? InboxDir = null);

/// <summary>
/// Native messaging (stdin/stdout) ile App named pipe'ı arasında iki yönlü köprü.
/// App'i YALNIZCA kullanıcı eylemi mesajları (download, qualities) için başlatır; ping/media/tabClosed/videoGeometry/
/// qualitiesCancel/qualitySelect App'i asla başlatmaz (kullanıcı tepsiden "Çıkış" yaptıysa App geri gelmesin).
/// App'e ulaşılamazsa download için accepted:false, qualities için ok:false yanıtı döner; diğerleri sessizce düşer.
/// </summary>
public sealed class HostRunner
{
    private readonly HostOptions _opt;
    private readonly HostLog _log;
    private readonly Stream _stdin;
    private readonly Stream _stdout;
    private readonly SemaphoreSlim _outLock = new(1, 1);
    private readonly SemaphoreSlim _connLock = new(1, 1);
    private readonly object _clientLock = new();
    private IpcClient? _client;
    private DateTime _lastLaunchFailure = DateTime.MinValue;

    public HostRunner(HostOptions opt, Stream stdin, Stream stdout, HostLog log)
    {
        _opt = opt; _stdin = stdin; _stdout = stdout; _log = log;
    }

    /// <summary>stdin kapanana kadar çalışır; temiz çıkışta 0.</summary>
    public async Task<int> RunAsync(CancellationToken ct = default)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                byte[]? raw;
                try { raw = await NativeMessaging.ReadAsync(_stdin, ct).ConfigureAwait(false); }
                catch (MessageTooLargeException ex) { _log.Write("Gelen mesaj reddedildi: " + ex.Message); continue; }
                catch (EndOfStreamException ex) { _log.Write("stdin yarım kapandı: " + ex.Message); break; }
                if (raw == null) break;
                await HandleFromBrowserAsync(raw, ct).ConfigureAwait(false);
            }
            _log.Write("stdin kapandı, çıkılıyor.");
            return 0;
        }
        catch (OperationCanceledException) { return 0; }
        catch (Exception ex) { _log.Write("Beklenmeyen hata: " + ex); return 1; }
        finally { DropClient(); }
    }

    private async Task HandleFromBrowserAsync(byte[] raw, CancellationToken ct)
    {
        var msg = IpcSerializer.TryDeserialize(Encoding.UTF8.GetString(raw));
        if (msg == null) { _log.Write("Anlaşılmayan tarayıcı mesajı atlandı."); return; }

        if (msg is DownloadMessage dl && _opt.InboxDir != null)
        {
            await HandleDownloadAsync(dl, ct).ConfigureAwait(false);
            return;
        }

        // En fazla iki deneme: mevcut bağlantı kopmuşsa yeniden bağlanıp bir kez daha yaz.
        bool mayLaunch = MayLaunchApp(msg);
        for (int attempt = 0; attempt < 2; attempt++)
        {
            var client = await EnsureConnectedAsync(mayLaunch, ct).ConfigureAwait(false);
            if (client == null) break;
            try { await client.SendAsync(msg, ct).ConfigureAwait(false); return; }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                _log.Write("Pipe'a yazılamadı: " + ex.Message);
                DropClient();
            }
        }

        // App'e ulaşılamadı.
        if (msg is DownloadMessage d)
        {
            _log.Write($"App yok; download {d.RequestId} reddedildi (tarayıcı kendi indirsin).");
            await WriteToBrowserAsync(new DownloadResultMessage(d.RequestId, false), ct).ConfigureAwait(false);
        }
        else if (msg is QualitiesMessage q)
        {
            // Yanıtsız bırakılırsa düğme menüsü 100 sn "Kaliteler okunuyor" döner: hemen hata dön.
            _log.Write($"App yok; qualities {q.RequestId} hata ile yanıtlandı.");
            await WriteToBrowserAsync(new QualitiesResultMessage(q.RequestId, false,
                Strings.TDownloaderIsNotRunningOrCouldNot, "error", null, null, null), ct).ConfigureAwait(false);
        }
        else
        {
            // ping dahil: cevap verilmez; eklenti zaman aşımıyla "App yok" sonucuna varır.
            _log.Write($"App yok; '{msg.GetType().Name}' düşürüldü.");
        }
    }

    private DateTime _lastLaunchOk = DateTime.MinValue;
    private readonly object _spoolDedupLock = new();
    private readonly Dictionary<string, DateTime> _recentSpoolUrls = new(StringComparer.OrdinalIgnoreCase);
    public Func<bool> IsAppProcessRunning { get; set; } = DefaultIsAppProcessRunning;

    public static bool IsDuplicateSpoolUrl(IDictionary<string, DateTime> recent, string url, DateTime utcNow, TimeSpan window)
    {
        if (string.IsNullOrEmpty(url)) return false;
        if (recent.TryGetValue(url, out var prev) && utcNow - prev < window)
            return true;
        recent[url] = utcNow;
        if (recent.Count > 100)
        {
            foreach (var kv in recent.Where(kv => utcNow - kv.Value >= window).ToList())
                recent.Remove(kv.Key);
            while (recent.Count > 100)
                recent.Remove(recent.OrderBy(kv => kv.Value).First().Key);
        }
        return false;
    }

    private bool CheckRecentSpoolDuplicate(string url)
    {
        lock (_spoolDedupLock)
            return IsDuplicateSpoolUrl(_recentSpoolUrls, url, DateTime.UtcNow, TimeSpan.FromSeconds(5));
    }

    public static bool DefaultIsAppProcessRunning()
    {
        try { return Process.GetProcessesByName("TDownloader").Length > 0; }
        catch { return false; }
    }

    public static bool ShouldLaunchApp(DateTime lastLaunchOk, DateTime utcNow, TimeSpan throttle, Func<bool> isAppRunning) =>
        utcNow - lastLaunchOk > throttle || !isAppRunning();

    /// <summary>
    /// download: App çalışıyorsa pipe'a iletir (App hemen downloadResult döner = ACK). Çalışmıyorsa isteği gelen kutusuna
    /// (inbox spool) atomik yazar, App'i --background başlatır ve HEMEN accepted:true döner; App açılınca kutuyu boşaltır.
    /// Başlatma imkânsızsa (exe yok / cooldown / başlatma hatası) dosya silinir ve accepted:false döner: indirme tarayıcıda sürer.
    /// </summary>
    private async Task HandleDownloadAsync(DownloadMessage d, CancellationToken ct)
    {
        var client = await EnsureConnectedAsync(false, ct).ConfigureAwait(false);   // ucuz bağlanma denemesi
        if (client != null)
        {
            try { await client.SendAsync(d, ct).ConfigureAwait(false); return; }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            { _log.Write("Pipe'a yazılamadı: " + ex.Message); DropClient(); }
        }

        bool inCooldown = DateTime.UtcNow - _lastLaunchFailure < _opt.RetryCooldown;
        if (inCooldown || !File.Exists(_opt.AppExePath))
        {
            _log.Write($"App yok/başlatılamaz; download {d.RequestId} reddedildi (tarayıcı kendi indirsin).");
            await WriteToBrowserAsync(new DownloadResultMessage(d.RequestId, false), ct).ConfigureAwait(false);
            return;
        }

        if (CheckRecentSpoolDuplicate(d.Url))
        {
            _log.Write($"Yinelenen indirme atlandı (5 sn içinde spool edildi): {d.RequestId}");
            await WriteToBrowserAsync(new DownloadResultMessage(d.RequestId, true), ct).ConfigureAwait(false);
            return;
        }

        string? spooled = null;
        try { spooled = InboxSpool.Write(_opt.InboxDir!, d); }
        catch (Exception ex) { _log.Write("Gelen kutusuna yazılamadı: " + ex.Message); }

        bool ok = spooled != null;
        if (ok && ShouldLaunchApp(_lastLaunchOk, DateTime.UtcNow, TimeSpan.FromSeconds(5), IsAppProcessRunning))
        {
            ok = TryLaunchApp();
            if (ok) _lastLaunchOk = DateTime.UtcNow; else _lastLaunchFailure = DateTime.UtcNow;
        }
        if (!ok && spooled != null) { try { File.Delete(spooled); } catch (IOException) { } }

        _log.Write(ok ? $"App kapalı; download {d.RequestId} gelen kutusuna yazıldı, App başlatıldı." : $"download {d.RequestId} reddedildi.");
        await WriteToBrowserAsync(new DownloadResultMessage(d.RequestId, ok), ct).ConfigureAwait(false);
        // ACK accepted kalır (dosya diskte güvende); ama App gerçekten ayağa kalktı mı? ~5 sn pipe'ı bekle, olmazsa günlüğe yaz.
        if (ok) _ = Task.Run(async () =>
        {
            try
            {
                using var probe = new IpcClient(_opt.PipeName);
                if (!await probe.ConnectAsync(TimeSpan.FromSeconds(5), CancellationToken.None).ConfigureAwait(false))
                    _log.Write($"UYARI: App başlatıldı ama pipe 5 sn içinde açılmadı; {d.RequestId} gelen kutusunda bekliyor (App açılınca işlenecek).");
            }
            catch (Exception ex) { _log.Write("App doğrulama hatası: " + ex.Message); }
        });
    }

    /// <summary>Yalnızca kullanıcı eylemi mesajları App'i başlatabilir (ping/media/tabClosed/... asla).</summary>
    public static bool MayLaunchApp(IpcMessage msg) => msg is DownloadMessage or QualitiesMessage;

    private async Task<IpcClient?> EnsureConnectedAsync(bool mayLaunch, CancellationToken ct)
    {
        await _connLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_clientLock) { if (_client is { IsConnected: true }) return _client; }
            DropClient();

            // Cooldown denetimi bağlanma denemesinden ÖNCE: yakın zamanda başlatma başarısız olduysa her mesajda 300 ms bağlanma
            // bekleme + yeniden başlatma yok (50 indirme x 300 ms = 15 sn takılma). Yine de App elle açılmış olabilir:
            // cooldown'da yalnızca tek ucuz (1 ms) deneme yapılır.
            bool inCooldown = DateTime.UtcNow - _lastLaunchFailure < _opt.RetryCooldown;
            bool cheap = inCooldown || !mayLaunch;      // başlatma yoksa uzun bekleme de yok: yalnızca ucuz bağlanma denemesi
            var c = new IpcClient(_opt.PipeName);
            if (await c.ConnectAsync(cheap ? TimeSpan.FromMilliseconds(mayLaunch ? 1 : 50) : TimeSpan.FromMilliseconds(300), ct).ConfigureAwait(false))
                return Adopt(c);
            if (cheap) { c.Dispose(); return null; }

            if (!TryLaunchApp()) { _lastLaunchFailure = DateTime.UtcNow; c.Dispose(); return null; }

            if (await c.ConnectAsync(_opt.AppStartTimeout, ct).ConfigureAwait(false))
                return Adopt(c);

            _log.Write($"App başlatıldı ama pipe {_opt.AppStartTimeout.TotalSeconds:0.#} sn içinde açılmadı.");
            _lastLaunchFailure = DateTime.UtcNow;
            c.Dispose();
            return null;
        }
        finally { _connLock.Release(); }
    }

    private IpcClient Adopt(IpcClient c)
    {
        lock (_clientLock) _client = c;
        _log.Write("Pipe'a bağlanıldı.");
        _ = Task.Run(() => PipeReaderAsync(c));
        return c;
    }

    // Host, Chrome'un native-messaging stdio boruları üzerinde çalışır. App bunları miras alırsa
    // (a) App'in her stdout yazısı protokolü bozar, (b) App boruları tutarak Chrome'un host kanalını
    // canlı tutar. Yönlendirme (Redirect*) ise okunmayan borularda tıkanma/handle sızıntısı yaratır.
    // UseShellExecute=true: CreateProcess bInheritHandles=false ile çalışır, hiçbir handle miras kalmaz.
    public static ProcessStartInfo BuildAppStartInfo(string exePath) => new(exePath, "--background")
    {
        UseShellExecute = true,
        WindowStyle = ProcessWindowStyle.Hidden,
        WorkingDirectory = Path.GetDirectoryName(exePath)!,
    };

    private bool TryLaunchApp()
    {
        try
        {
            if (!File.Exists(_opt.AppExePath)) { _log.Write("App bulunamadı: " + _opt.AppExePath); return false; }
            _log.Write("App başlatılıyor: " + _opt.AppExePath + " --background");
            var psi = BuildAppStartInfo(_opt.AppExePath);
            using var p = Process.Start(psi);
            return p != null;
        }
        catch (Exception ex) { _log.Write("App başlatılamadı: " + ex.Message); return false; }
    }

    private async Task PipeReaderAsync(IpcClient c)
    {
        try
        {
            while (true)
            {
                var msg = await c.ReceiveAsync().ConfigureAwait(false);
                if (msg == null) break;
                await WriteToBrowserAsync(msg, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException) { }
        catch (Exception ex) { _log.Write("Pipe okuyucu hatası: " + ex.Message); }
        finally
        {
            _log.Write("Pipe bağlantısı kapandı.");
            lock (_clientLock) { if (ReferenceEquals(_client, c)) _client = null; }
            c.Dispose();
        }
    }

    /// <summary>
    /// Tarayıcıya giden mesaj 1 MB sınırını aşıyorsa kırpar (sessizce düşürmez): kalite listesi seçenekleri yarılanır;
    /// kırpılamayan mesaj için null döner. Dönen baytlar sınır içindedir.
    /// </summary>
    public static byte[]? FitForBrowser(IpcMessage msg, out string? note)
    {
        note = null;
        var bytes = Encoding.UTF8.GetBytes(IpcSerializer.Serialize(msg));
        if (bytes.Length <= NativeMessaging.MaxMessageBytes) return bytes;
        if (msg is QualitiesResultMessage { Options: { Count: > 1 } opts } q)
        {
            int n = opts.Count;
            while (n > 1)
            {
                n /= 2;
                var trimmed = Encoding.UTF8.GetBytes(IpcSerializer.Serialize(q with { Options = opts.Take(n).ToList() }));
                if (trimmed.Length <= NativeMessaging.MaxMessageBytes)
                {
                    note = $"qualitiesResult {bytes.Length} bayt > sınır; seçenekler {opts.Count} -> {n} kırpıldı.";
                    return trimmed;
                }
            }
        }
        note = $"{msg.GetType().Name} {bytes.Length} bayt > sınır ve kırpılamadı; düşürüldü.";
        return null;
    }

    private async Task WriteToBrowserAsync(IpcMessage msg, CancellationToken ct)
    {
        var bytes = FitForBrowser(msg, out var note);
        if (note != null) _log.Write("Giden mesaj: " + note);
        if (bytes == null) return;
        await _outLock.WaitAsync(ct).ConfigureAwait(false);
        try { await NativeMessaging.WriteAsync(_stdout, bytes, ct).ConfigureAwait(false); }
        catch (MessageTooLargeException ex) { _log.Write("Giden mesaj reddedildi: " + ex.Message); }
        catch (IOException ex) { _log.Write("stdout yazılamadı: " + ex.Message); }
        finally { _outLock.Release(); }
    }

    private void DropClient()
    {
        IpcClient? c;
        lock (_clientLock) { c = _client; _client = null; }
        c?.Dispose();
    }
}
