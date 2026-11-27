using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Kala.Services;

public sealed record LyricLine(TimeSpan Time, string Text);

/// <summary>
/// Mengambil lirik tersinkronisasi presisi milidetik (LRC) dengan menggabungkan
/// LRCLIB (https://lrclib.net), LrcApi mirror (https://api.lrc.cx), dan NetEase Cloud Music LRC API
/// agar lagu Indonesia maupun internasional selalu tampil dan sinkron.
/// </summary>
public static class LyricsService
{
    // Koneksi langsung (bypass system/WPAD proxy yang sering mati di luar jaringan kantor)
    private static readonly HttpClient HttpDirect = CreateClient(useProxy: false);
    // Fallback via system proxy bila jaringan mewajibkan proxy korporat
    private static readonly HttpClient HttpProxy = CreateClient(useProxy: true);

    private static readonly Dictionary<string, List<LyricLine>> Cache = new();
    private const int MaxCacheEntries = 40;
    private static readonly Regex TimeTag = new(@"\[(\d+):(\d+(?:[\.:]\d+)?)\]", RegexOptions.Compiled);
    private static readonly Regex LeadingTimeTags = new(@"^\s*(?:\[(\d+):(\d+(?:[\.:]\d+)?)\]\s*)+", RegexOptions.Compiled);
    private static readonly Regex InlineWordTimeTag = new(@"<\d+:\d+(?:[\.:]\d+)?>", RegexOptions.Compiled);
    private static readonly Regex OffsetTag = new(@"\[offset:\s*([+-]?\d+)\s*\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex CreditLineRegex = new(
        @"^\s*(?:(作词|作曲|编曲|制作人?|混音|母带|录音|吉他|贝斯|鼓|弦乐|和声|统筹|出品|发行|监制|词\s*[:：]|曲\s*[:：]|lyricist|composer|arranger|producer|mixed by|mastered by|recorded by|written by|cipt(?:aan|\.)?|vokal|penyanyi|artis|artist|judul|title|album|lirik(?:\s+oleh|\s+by)?|musik(?:\s+oleh|\s+by)?|aransemen|produser|dinyanyikan(?:\s+oleh)?)\s*[:：\-]|(lirik\s+oleh|musik\s+oleh|ciptaan|dinyanyikan\s+oleh|arranged\s+by|produced\s+by|written\s+by|lyrics\s+by|music\s+by)\s+\S)",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex PureInstrumentalMarkerRegex = new(
        @"^[\s\(\[\{♪♫•·\.\-~_]*(intro|musik|music|instrumental|interlude|outro|solo|guitar\s+solo)[\s\)\]\}♪♫•·\.\-~_:0-9]*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static HttpClient CreateClient(bool useProxy)
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = useProxy,
            ConnectTimeout = TimeSpan.FromSeconds(3.5),
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                // Cegah gagal handshake TLS akibat CRYPT_E_REVOCATION_OFFLINE atau perbedaan tanggal jam sistem
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Kala/0.4");
        c.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/plain, */*");
        return c;
    }

    private static async Task<string?> HttpGetStringAsync(string url, double timeoutSeconds = 4.0)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var resp = await HttpDirect.GetAsync(url, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsStringAsync(cts.Token);
        }
        catch
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(3.0, timeoutSeconds)));
                using var resp = await HttpProxy.GetAsync(url, cts.Token);
                if (!resp.IsSuccessStatusCode) return null;
                return await resp.Content.ReadAsStringAsync(cts.Token);
            }
            catch
            {
                throw;
            }
        }
    }

    private static async Task<string?> HttpSendStringAsync(Func<HttpRequestMessage> reqFactory, double timeoutSeconds = 4.0)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            using var req = reqFactory();
            using var resp = await HttpDirect.SendAsync(req, cts.Token);
            if (!resp.IsSuccessStatusCode) return null;
            return await resp.Content.ReadAsStringAsync(cts.Token);
        }
        catch
        {
            try
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(3.0, timeoutSeconds)));
                using var req = reqFactory();
                using var resp = await HttpProxy.SendAsync(req, cts.Token);
                if (!resp.IsSuccessStatusCode) return null;
                return await resp.Content.ReadAsStringAsync(cts.Token);
            }
            catch
            {
                throw;
            }
        }
    }

    public static void ClearCache()
    {
        lock (Cache)
        {
            Cache.Clear();
        }
    }

    public static async Task<List<LyricLine>?> GetAsync(string title, string artist, string album, TimeSpan duration)
    {
        var (t, a, coreTitle) = Clean(title, artist, album);
        if (string.IsNullOrWhiteSpace(t)) return null;

        double targetSec = duration.TotalSeconds;
        string variantKey = GetVariantSignature(t, album);
        int durBucket = targetSec > 5 ? (int)Math.Round(targetSec / 4.0) * 4 : 0;
        string cacheKey = $"{NormalizeText(coreTitle)}|{NormalizeText(a)}|{variantKey}|{durBucket}".ToLowerInvariant();
        lock (Cache)
        {
            if (Cache.TryGetValue(cacheKey, out var cached) && cached.Count > 0)
                return cached;
        }

        string primaryArtist = SplitPrimaryArtist(a);
        string targetVariantContext = string.IsNullOrWhiteSpace(album) ? t : $"{t} {album}";
        bool isVariantTrack = !string.IsNullOrEmpty(variantKey);

        string? bestLrc = null;
        double bestLrcDiff = double.MaxValue;
        string? plainFallback = null;

        // 1. Coba LRCLIB (/api/get & /api/search) dengan deteksi cepat bila host tidak dapat dijangkau
        bool lrcLibOnline = true;
        try
        {
            if (targetSec > 5 && !string.IsNullOrWhiteSpace(album) && !string.IsNullOrWhiteSpace(a))
            {
                var getUrl = "https://lrclib.net/api/get" +
                             $"?track_name={E(t)}&artist_name={E(a)}&album_name={E(album)}" +
                             $"&duration={(int)Math.Round(targetSec)}";
                var (sGet, diffGet, pGet, okGet) = await TryGetSingleLrcLibAsync(getUrl, targetSec, targetVariantContext);
                lrcLibOnline = okGet;
                if (sGet != null)
                {
                    bestLrc = sGet;
                    bestLrcDiff = diffGet;
                }
                plainFallback ??= pGet;
            }

            if (lrcLibOnline && (bestLrc == null || bestLrcDiff > 3.0) && !string.IsNullOrWhiteSpace(primaryArtist))
            {
                var getSimpleUrl = $"https://lrclib.net/api/get?track_name={E(t)}&artist_name={E(primaryArtist)}" +
                                   (targetSec > 5 ? $"&duration={(int)Math.Round(targetSec)}" : "");
                var (sGet2, diffGet2, pGet2, okGet2) = await TryGetSingleLrcLibAsync(getSimpleUrl, targetSec, targetVariantContext);
                lrcLibOnline = okGet2;
                if (sGet2 != null && diffGet2 < bestLrcDiff)
                {
                    bestLrc = sGet2;
                    bestLrcDiff = diffGet2;
                }
                plainFallback ??= pGet2;
            }

            if (lrcLibOnline && (bestLrc == null || bestLrcDiff > 3.5))
            {
                var searchUrl1 = $"https://lrclib.net/api/search?track_name={E(t)}" +
                                 (string.IsNullOrWhiteSpace(primaryArtist) ? "" : $"&artist_name={E(primaryArtist)}");
                var (s1, diff1, p1, ok1) = await SearchLrcLibAsync(searchUrl1, t, coreTitle, primaryArtist, a, targetSec, targetVariantContext);
                lrcLibOnline = ok1;
                if (s1 != null && diff1 < bestLrcDiff)
                {
                    bestLrc = s1;
                    bestLrcDiff = diff1;
                }
                plainFallback ??= p1;
            }

            if (lrcLibOnline && (bestLrc == null || bestLrcDiff > 3.5) && !string.Equals(coreTitle, t, StringComparison.OrdinalIgnoreCase))
            {
                var searchUrlCore = $"https://lrclib.net/api/search?track_name={E(coreTitle)}" +
                                    (string.IsNullOrWhiteSpace(primaryArtist) ? "" : $"&artist_name={E(primaryArtist)}");
                var (sCore, diffCore, pCore, okCore) = await SearchLrcLibAsync(searchUrlCore, t, coreTitle, primaryArtist, a, targetSec, targetVariantContext);
                lrcLibOnline = okCore;
                if (sCore != null && diffCore < bestLrcDiff)
                {
                    bestLrc = sCore;
                    bestLrcDiff = diffCore;
                }
                plainFallback ??= pCore;
            }

            if (lrcLibOnline && (bestLrc == null || bestLrcDiff > 4.0))
            {
                string qTitle = isVariantTrack ? t : coreTitle;
                string q = string.IsNullOrWhiteSpace(primaryArtist) ? qTitle : $"{primaryArtist} {qTitle}";
                var (s2, diff2, p2, ok2) = await SearchLrcLibAsync(
                    $"https://lrclib.net/api/search?q={E(q)}",
                    t, coreTitle, primaryArtist, a, targetSec, targetVariantContext);
                lrcLibOnline = ok2;
                if (s2 != null && diff2 < bestLrcDiff)
                {
                    bestLrc = s2;
                    bestLrcDiff = diff2;
                }
                plainFallback ??= p2;
            }

            if (lrcLibOnline && bestLrc == null && !string.IsNullOrWhiteSpace(primaryArtist))
            {
                var (s3, diff3, p3, _) = await SearchLrcLibAsync(
                    $"https://lrclib.net/api/search?q={E(t)}",
                    t, coreTitle, primaryArtist, a, targetSec, targetVariantContext);
                if (s3 != null && diff3 < bestLrcDiff)
                {
                    bestLrc = s3;
                    bestLrcDiff = diff3;
                }
                plainFallback ??= p3;
            }
        }
        catch
        {
            // Lanjut ke sumber kedua bila LRCLIB gagal
        }

        // 2. Cari dari NetEase Cloud Music bila LRCLIB belum menemukan syncedLyrics yang presisi
        if (bestLrc == null || bestLrcDiff > 3.5)
        {
            try
            {
                var (neLrc, neDiff, nePlain) = await SearchNetEaseSyncedAsync(t, coreTitle, primaryArtist, a, targetSec, targetVariantContext);
                if (neLrc != null && (bestLrc == null || neDiff < bestLrcDiff))
                {
                    bestLrc = neLrc;
                    bestLrcDiff = neDiff;
                }
                plainFallback ??= nePlain;
            }
            catch
            {
                // Abaikan
            }
        }

        // 3. Fallback ke LrcApi mirror (api.lrc.cx) hanya bila belum ada syncedLyrics dan durasi kompatibel
        if (bestLrc == null)
        {
            try
            {
                var (mirrorLrc, mirrorPlain) = await SearchLrcCxMirrorAsync(t, coreTitle, primaryArtist, targetSec, isVariantTrack);
                if (mirrorLrc != null)
                {
                    bestLrc = mirrorLrc;
                    bestLrcDiff = 0;
                }
                plainFallback ??= mirrorPlain;
            }
            catch
            {
                // Abaikan
            }
        }

        List<LyricLine>? lines = null;
        if (bestLrc != null)
        {
            lines = Parse(bestLrc, coreTitle, primaryArtist);
        }
        if ((lines == null || lines.Count == 0) && plainFallback != null)
        {
            lines = ParsePlain(plainFallback, duration);
        }

        if (lines != null && lines.Count == 0) lines = null;

        // Hanya simpan ke cache bila lirik berhasil ditemukan (jangan pernah cache null agar bisa retry)
        if (lines != null && lines.Count > 0)
        {
            lock (Cache)
            {
                if (Cache.Count >= MaxCacheEntries)
                    Cache.Clear();
                Cache[cacheKey] = lines;
            }
        }

        return lines;
    }

    private static async Task<(string? Synced, double Diff, string? Plain, bool NetworkOk)> TryGetSingleLrcLibAsync(
        string url, double targetSec, string targetVariantContext)
    {
        try
        {
            var body = await HttpGetStringAsync(url, 3.8);
            if (string.IsNullOrWhiteSpace(body)) return (null, double.MaxValue, null, true);

            using var doc = JsonDocument.Parse(body);
            var synced = Str(doc.RootElement, "syncedLyrics");
            var plain = Str(doc.RootElement, "plainLyrics");
            if (synced != null && TimeTag.IsMatch(synced))
            {
                string itemTitle = Str(doc.RootElement, "trackName") ?? "";
                string itemAlbum = Str(doc.RootElement, "albumName") ?? "";
                bool variantMismatch = HasVariantMismatch(targetVariantContext, $"{itemTitle} {itemAlbum}");

                double d = doc.RootElement.TryGetProperty("duration", out var durProp) && durProp.ValueKind == JsonValueKind.Number
                    ? durProp.GetDouble() : 0;
                double diff = targetSec > 5 && d > 0 ? Math.Abs(d - targetSec) : (variantMismatch ? 99.0 : 0);

                // Tolak LRC single-get bila versi Live/Studio berbeda dan durasinya melenceng (> 3.5 detik)
                double maxAllowedDiff = variantMismatch ? 3.5 : 10.0;
                if (targetSec > 5 && diff > maxAllowedDiff)
                    return (null, double.MaxValue, plain, true);

                return (synced, diff + (variantMismatch ? 15.0 : 0), plain, true);
            }
            return (null, double.MaxValue, plain, true);
        }
        catch
        {
            return (null, double.MaxValue, null, false);
        }
    }

    private static async Task<(string? Synced, double Diff, string? Plain, bool NetworkOk)> SearchLrcLibAsync(
        string url, string cleanTitle, string coreTitle, string primaryArtist, string fullArtist, double targetSec, string targetVariantContext)
    {
        try
        {
            var body = await HttpGetStringAsync(url, 4.2);
            if (string.IsNullOrWhiteSpace(body)) return (null, double.MaxValue, null, true);
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return (null, double.MaxValue, null, true);

            string? bestSynced = null;
            string? bestPlain = null;
            double bestScore = double.MaxValue;
            double bestPlainScore = double.MaxValue;
            double bestDiff = double.MaxValue;

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                var synced = Str(item, "syncedLyrics");
                var plain = Str(item, "plainLyrics");
                if (synced == null && plain == null) continue;

                string itemTitle = Str(item, "trackName") ?? "";
                string itemArtist = Str(item, "artistName") ?? "";
                string itemAlbum = Str(item, "albumName") ?? "";

                double titlePenalty = Math.Min(
                    ScoreTitleMatch(itemTitle, cleanTitle),
                    ScoreTitleMatch(itemTitle, coreTitle));
                if (titlePenalty >= 100.0) continue;

                double artistPenalty = ScoreArtistMatch(itemArtist, primaryArtist, fullArtist);
                if (artistPenalty >= 100.0) continue;

                bool variantMismatch = HasVariantMismatch(targetVariantContext, $"{itemTitle} {itemAlbum}");

                double d = item.TryGetProperty("duration", out var dur) && dur.ValueKind == JsonValueKind.Number
                    ? dur.GetDouble() : 0;
                double diff = targetSec > 5 && d > 0 ? Math.Abs(d - targetSec) : (variantMismatch ? 30.0 : 2.5);

                double variantPenalty = variantMismatch ? 35.0 : 0.0;
                double score = diff + titlePenalty + artistPenalty + variantPenalty;

                if (plain != null && score < bestPlainScore)
                {
                    bestPlainScore = score;
                    bestPlain = plain;
                }

                // Jangan gunakan synced LRC versi Studio untuk lagu Live (atau sebaliknya) bila durasinya terpaut > 3.5 detik
                double maxAllowedDiff = variantMismatch ? 3.5 : 12.0;
                if (targetSec > 5 && diff > maxAllowedDiff)
                    continue;

                if (synced != null && TimeTag.IsMatch(synced) && score < bestScore)
                {
                    bestScore = score;
                    bestDiff = diff;
                    bestSynced = synced;
                }
            }

            if (bestSynced != null)
                return (bestSynced, bestDiff, bestPlain, true);
            return (null, double.MaxValue, bestPlain, true);
        }
        catch
        {
            return (null, double.MaxValue, null, false);
        }
    }

    private static async Task<(string? Synced, double Diff, string? Plain)> SearchNetEaseSyncedAsync(
        string cleanTitle, string coreTitle, string primaryArtist, string fullArtist, double targetSec, string targetVariantContext)
    {
        bool isVariant = !string.IsNullOrEmpty(GetVariantSignature(cleanTitle, targetVariantContext));
        string searchTitle = isVariant ? cleanTitle : coreTitle;
        string query = string.IsNullOrWhiteSpace(primaryArtist) ? searchTitle : $"{searchTitle} {primaryArtist}";
        var candidates = new List<(long Id, double Diff, double Score, bool VariantMismatch)>();

        string[] endpoints =
        {
            "https://music.163.com/api/cloudsearch/pc",
            "https://music.163.com/api/search/get"
        };

        foreach (var endpoint in endpoints)
        {
            try
            {
                var body = await HttpSendStringAsync(() =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Post, endpoint);
                    req.Headers.Referrer = new Uri("https://music.163.com/");
                    req.Headers.TryAddWithoutValidation("Cookie", "os=pc; appver=2.9.7; NMTID=00O7b");
                    req.Content = new StringContent(
                        $"s={E(query)}&type=1&offset=0&total=true&limit=12",
                        Encoding.UTF8,
                        "application/x-www-form-urlencoded");
                    return req;
                }, 3.5);

                if (string.IsNullOrWhiteSpace(body)) continue;

                using var doc = JsonDocument.Parse(body);
                if (!doc.RootElement.TryGetProperty("result", out var result) ||
                    result.ValueKind != JsonValueKind.Object ||
                    !result.TryGetProperty("songs", out var songs) ||
                    songs.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var song in songs.EnumerateArray())
                {
                    if (!song.TryGetProperty("id", out var idProp) || !idProp.TryGetInt64(out long songId))
                        continue;

                    string sName = Str(song, "name") ?? "";
                    string sAlbum = "";
                    if (song.TryGetProperty("al", out var alProp) && alProp.ValueKind == JsonValueKind.Object)
                        sAlbum = Str(alProp, "name") ?? "";
                    else if (song.TryGetProperty("album", out var albProp) && albProp.ValueKind == JsonValueKind.Object)
                        sAlbum = Str(albProp, "name") ?? "";

                    double titlePenalty = Math.Min(
                        ScoreTitleMatch(sName, cleanTitle),
                        ScoreTitleMatch(sName, coreTitle));
                    if (titlePenalty >= 100.0) continue;

                    var artistNames = new List<string>();
                    if (song.TryGetProperty("ar", out var arProp) && arProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ar in arProp.EnumerateArray())
                        {
                            var n = Str(ar, "name");
                            if (n != null) artistNames.Add(n);
                        }
                    }
                    else if (song.TryGetProperty("artists", out var artistsProp) && artistsProp.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var ar in artistsProp.EnumerateArray())
                        {
                            var n = Str(ar, "name");
                            if (n != null) artistNames.Add(n);
                        }
                    }

                    string joinedArtists = string.Join(", ", artistNames);
                    double artistPenalty = ScoreArtistMatch(joinedArtists, primaryArtist, fullArtist);
                    if (artistPenalty >= 100.0) continue;

                    double durMs = 0;
                    if (song.TryGetProperty("dt", out var dtProp) && dtProp.ValueKind == JsonValueKind.Number)
                        durMs = dtProp.GetDouble();
                    else if (song.TryGetProperty("duration", out var durProp) && durProp.ValueKind == JsonValueKind.Number)
                        durMs = durProp.GetDouble();

                    double durSec = durMs / 1000.0;
                    bool variantMismatch = HasVariantMismatch(targetVariantContext, $"{sName} {sAlbum}");
                    double diff = targetSec > 5 && durSec > 0 ? Math.Abs(durSec - targetSec) : (variantMismatch ? 30.0 : 2.5);
                    double variantPenalty = variantMismatch ? 35.0 : 0.0;
                    double score = diff + titlePenalty + artistPenalty + variantPenalty;

                    candidates.Add((songId, diff, score, variantMismatch));
                }

                if (candidates.Count > 0) break;
            }
            catch
            {
                // Jika koneksi ke music.163.com timeout/gagal jaringan, hentikan agar tidak menunggu lama
                break;
            }
        }

        candidates.Sort((x, y) => x.Score.CompareTo(y.Score));

        string? plainFallback = null;
        foreach (var cand in candidates.Take(4))
        {
            double maxAllowedDiff = cand.VariantMismatch ? 3.5 : 12.0;
            bool allowSynced = targetSec <= 5 || cand.Diff <= maxAllowedDiff;
            if (!allowSynced && plainFallback != null) continue;

            try
            {
                var lyrBody = await HttpSendStringAsync(() =>
                {
                    var lyrReq = new HttpRequestMessage(
                        HttpMethod.Get,
                        $"https://music.163.com/api/song/lyric?os=pc&id={cand.Id}&lv=-1&kv=-1&tv=-1");
                    lyrReq.Headers.Referrer = new Uri("https://music.163.com/");
                    lyrReq.Headers.TryAddWithoutValidation("Cookie", "os=pc; appver=2.9.7; NMTID=00O7b");
                    return lyrReq;
                }, 3.5);

                if (string.IsNullOrWhiteSpace(lyrBody)) continue;

                using var lyrDoc = JsonDocument.Parse(lyrBody);
                if (lyrDoc.RootElement.TryGetProperty("lrc", out var lrcObj) &&
                    lrcObj.ValueKind == JsonValueKind.Object)
                {
                    var lrcText = Str(lrcObj, "lyric");
                    if (!string.IsNullOrWhiteSpace(lrcText))
                    {
                        if (TimeTag.IsMatch(lrcText))
                        {
                            var parsed = Parse(lrcText, coreTitle, primaryArtist);
                            if (parsed.Count >= 2 && allowSynced)
                                return (lrcText, cand.Diff, plainFallback);
                        }
                        else
                        {
                            plainFallback ??= lrcText;
                        }
                    }
                }
            }
            catch
            {
                break;
            }
        }

        return (null, double.MaxValue, plainFallback);
    }

    private static async Task<(string? Synced, string? Plain)> SearchLrcCxMirrorAsync(
        string cleanTitle, string coreTitle, string primaryArtist, double targetSec, bool isVariantTrack)
    {
        try
        {
            string queryTitle = isVariantTrack ? cleanTitle : coreTitle;
            var url = $"https://api.lrc.cx/lyrics?title={E(queryTitle)}" +
                      (string.IsNullOrWhiteSpace(primaryArtist) ? "" : $"&artist={E(primaryArtist)}");
            string? body = (await HttpGetStringAsync(url, 3.8))?.Trim();
            if (string.IsNullOrWhiteSpace(body)) return (null, null);

            if (TimeTag.IsMatch(body))
            {
                var parsed = Parse(body, coreTitle, primaryArtist);
                if (parsed.Count >= 2)
                {
                    // Karena api.lrc.cx tidak mengembalikan metadata durasi, pastikan timestamp terakhir LRC masuk akal terhadap durasi lagu
                    if (targetSec > 30)
                    {
                        double lastLyricSec = parsed[^1].Time.TotalSeconds;
                        // Jika LRC berhenti > 50 detik sebelum lagu berakhir atau melebihi durasi lagu, kemungkinan beda versi (Studio vs Live)
                        if (lastLyricSec > targetSec + 4.0 || (isVariantTrack && targetSec - lastLyricSec > 40.0))
                            return (null, null);
                    }
                    return (body, null);
                }
            }
            return (null, body);
        }
        catch
        {
            return (null, null);
        }
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString() : null;

    private static string E(string s) => Uri.EscapeDataString(s);

    public static List<LyricLine> Parse(string lrc, string? coreTitle = null, string? primaryArtist = null)
    {
        double offsetMs = 0;
        var offsetMatch = OffsetTag.Match(lrc);
        if (offsetMatch.Success && double.TryParse(offsetMatch.Groups[1].Value, NumberStyles.Any, CultureInfo.InvariantCulture, out double parsedOffset))
        {
            offsetMs = parsedOffset;
        }

        string normTitle = NormalizeText(coreTitle ?? "");
        string normArtist = NormalizeText(primaryArtist ?? "");

        var rawList = new List<LyricLine>();
        foreach (var raw in lrc.Split('\n'))
        {
            var leadMatch = LeadingTimeTags.Match(raw);
            var matches = leadMatch.Success ? TimeTag.Matches(leadMatch.Value) : TimeTag.Matches(raw);
            if (matches.Count == 0) continue;

            var text = TimeTag.Replace(raw, "");
            text = InlineWordTimeTag.Replace(text, "").Trim();

            // Abaikan baris kredit komposer/penulis lirik di awal lagu agar tidak mengganggu sinkronisasi intro
            if (!string.IsNullOrWhiteSpace(text) && CreditLineRegex.IsMatch(text))
                continue;

            foreach (Match m in matches)
            {
                if (!int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int min))
                    continue;
                if (!double.TryParse(m.Groups[2].Value.Replace(':', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double sec))
                    continue;
                double totalMs = (min * 60 + sec) * 1000.0 - offsetMs;
                if (totalMs < 0) totalMs = 0;
                rawList.Add(new LyricLine(TimeSpan.FromMilliseconds(totalMs), text));
            }
        }

        rawList.Sort((x, y) => x.Time.CompareTo(y.Time));

        // Bersihkan baris kosong pendek, marker "Intro"/"Musik", atau banner judul/artis di awal lagu
        // supaya lirik pertama (_lyrics[0]) benar-benar jatuh tepat saat vokal mulai bernyanyi.
        var list = new List<LyricLine>(rawList.Count);
        for (int i = 0; i < rawList.Count; i++)
        {
            var cur = rawList[i];
            if (string.IsNullOrWhiteSpace(cur.Text) || PureInstrumentalMarkerRegex.IsMatch(cur.Text))
            {
                if (list.Count == 0) continue; // Abaikan baris kosong / marker "Intro" sebelum lirik pertama mulai
                double nextTimeSec = i + 1 < rawList.Count
                    ? rawList[i + 1].Time.TotalSeconds
                    : cur.Time.TotalSeconds + 10.0;
                if (nextTimeSec - cur.Time.TotalSeconds < 8.0)
                    continue;
                cur = new LyricLine(cur.Time, "");
            }
            else if (list.Count <= 1 && cur.Time.TotalSeconds <= 18.0 && !string.IsNullOrEmpty(normTitle))
            {
                double nextNonEmptySec = cur.Time.TotalSeconds;
                for (int j = i + 1; j < rawList.Count; j++)
                {
                    if (!string.IsNullOrWhiteSpace(rawList[j].Text) && !PureInstrumentalMarkerRegex.IsMatch(rawList[j].Text))
                    {
                        nextNonEmptySec = rawList[j].Time.TotalSeconds;
                        break;
                    }
                }

                // Banyak file LRC menaruh "[00:00.00] Judul Lagu - Artis" di detik awal sebelum intro panjang.
                // Abaikan baris header tersebut bila teksnya hanya mengulang judul/artis dan ada jeda intro ke baris berikutnya.
                if (cur.Time.TotalSeconds <= 4.0 || (nextNonEmptySec - cur.Time.TotalSeconds >= 4.0))
                {
                    string normLine = NormalizeText(cur.Text);
                    if (IsHeaderTitleOrArtistEcho(normLine, normTitle, normArtist))
                        continue;
                }
            }

            // Jika ada dua timestamp identik, utamakan yang berisi teks
            if (list.Count > 0 && Math.Abs((list[^1].Time - cur.Time).TotalMilliseconds) < 40)
            {
                if (string.IsNullOrWhiteSpace(list[^1].Text) && !string.IsNullOrWhiteSpace(cur.Text))
                    list[^1] = cur;
                continue;
            }
            list.Add(cur);
        }

        return list;
    }

    private static bool IsHeaderTitleOrArtistEcho(string normLine, string normTitle, string normArtist)
    {
        if (string.IsNullOrEmpty(normLine)) return true;
        if (!string.IsNullOrEmpty(normTitle) && normLine == normTitle) return true;
        if (!string.IsNullOrEmpty(normArtist) && normLine == normArtist) return true;

        if (!string.IsNullOrEmpty(normTitle) && !string.IsNullOrEmpty(normArtist))
        {
            if (normLine.Contains(normTitle, StringComparison.Ordinal) &&
                normLine.Contains(normArtist, StringComparison.Ordinal) &&
                normLine.Length <= normTitle.Length + normArtist.Length + 12)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Jika lagu benar-benar hanya punya plainLyrics (tanpa timestamp di semua sumber), bagi proporsional dengan offset intro.</summary>
    private static List<LyricLine> ParsePlain(string plain, TimeSpan duration)
    {
        var rawLines = new List<string>();
        foreach (var r in plain.Split('\n'))
        {
            var trimmed = r.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed) && !CreditLineRegex.IsMatch(trimmed))
                rawLines.Add(trimmed);
        }
        var list = new List<LyricLine>();
        if (rawLines.Count == 0) return list;

        double introSec = duration.TotalSeconds > 40 ? 10.0 : 2.5;
        double activeSec = duration.TotalSeconds > 40 ? (duration.TotalSeconds - introSec) * 0.90 : rawLines.Count * 3.6;
        double step = Math.Max(1.8, activeSec / rawLines.Count);
        for (int i = 0; i < rawLines.Count; i++)
        {
            list.Add(new LyricLine(TimeSpan.FromSeconds(introSec + i * step), rawLines[i]));
        }
        return list;
    }

    /// <summary>
    /// Menormalisasi teks untuk perbandingan judul/artis tanpa memotong bagian kiri tanda '-'
    /// dan mengganti tanda baca seperti '-' dengan spasi (agar "Hati-Hati" cocok dengan "Hati Hati").
    /// </summary>
    private static string NormalizeText(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";

        // Buang tag dalam kurung seperti (Official...), (Remastered...), (feat...)
        string cleaned = Regex.Replace(s,
            @"[\(\[【][^\)\]】]*(official|lyric|lirik|video|audio|mv|m/v|visuali[sz]er|hd|4k|remaster(ed)?|explicit|clean|feat\.?|ft\.?|with|from\s|ost|soundtrack|version|edit|mix|live|acoustic|akustik|stripped|bonus|deluxe)[^\)\]】]*[\)\]】]",
            " ", RegexOptions.IgnoreCase);

        // Buang akhiran setelah " - " bila berupa keterangan edisi/remaster
        int dash = cleaned.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0)
        {
            string right = cleaned[(dash + 3)..].Trim();
            if (Regex.IsMatch(right, @"remaster(ed)?|version|edit|mix|live|mono|stereo|from\s|ost|soundtrack|acoustic|akustik|stripped|single|bonus|deluxe|session|recorded|\b(19|20)\d{2}\b", RegexOptions.IgnoreCase))
            {
                cleaned = cleaned[..dash];
            }
        }

        string formD = cleaned.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(formD.Length);
        foreach (char c in formD)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat == UnicodeCategory.NonSpacingMark) continue;

            if (char.IsLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
            else if (c == '&' || c == '+')
            {
                sb.Append(' ');
            }
            else
            {
                sb.Append(' ');
            }
        }
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static double ScoreTitleMatch(string candidateTitle, string targetTitle)
    {
        string c = NormalizeText(candidateTitle);
        string t = NormalizeText(targetTitle);
        if (string.IsNullOrEmpty(c) || string.IsNullOrEmpty(t)) return 100.0;
        if (c == t) return 0.0;
        if (c.Contains(t, StringComparison.Ordinal) || t.Contains(c, StringComparison.Ordinal))
            return 2.5;

        // Cek kemiripan kata (token overlap)
        var cWords = c.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var tWords = t.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tWords.Length == 0 || cWords.Length == 0) return 100.0;

        int matched = tWords.Count(tw => cWords.Any(cw => cw == tw || (tw.Length >= 4 && (cw.Contains(tw) || tw.Contains(cw)))));
        double ratio = (double)matched / tWords.Length;
        if (ratio >= 0.75) return 5.0;
        if (ratio >= 0.50) return 12.0;
        return 100.0;
    }

    private static double ScoreArtistMatch(string candidateArtist, string primaryArtist, string fullArtist)
    {
        if (string.IsNullOrWhiteSpace(primaryArtist) && string.IsNullOrWhiteSpace(fullArtist))
            return 0.0;

        string c = NormalizeText(candidateArtist);
        string p = NormalizeText(primaryArtist);
        string f = NormalizeText(fullArtist);
        if (string.IsNullOrEmpty(c)) return 15.0;

        if (!string.IsNullOrEmpty(p) && (c == p || c.Contains(p, StringComparison.Ordinal) || p.Contains(c, StringComparison.Ordinal)))
            return 0.0;
        if (!string.IsNullOrEmpty(f) && (c == f || c.Contains(f, StringComparison.Ordinal) || f.Contains(c, StringComparison.Ordinal)))
            return 0.0;

        var cTokens = c.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var fTokens = (string.IsNullOrEmpty(f) ? p : f).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        int common = fTokens.Count(ft => ft.Length >= 2 && cTokens.Contains(ft));
        if (common > 0) return 4.0;

        // Jangan langsung buang kandidat bila judul sudah cocok (beri penalti saja agar kandidat dengan artis cocok tetap menang)
        return 18.0;
    }

    private static readonly (string Key, string[] Tokens)[] VariantGroups =
    {
        ("live",         new[] { "live", "concert", "konser" }),
        ("acoustic",     new[] { "acoustic", "akustik", "stripped", "unplugged" }),
        ("remix",        new[] { "remix", "dj" }),
        ("spedup",       new[] { "sped up", "nightcore" }),
        ("slowed",       new[] { "slowed", "reverb" }),
        ("karaoke",      new[] { "karaoke", "minus one" }),
        ("instrumental", new[] { "instrumental" }),
        ("cover",        new[] { "cover" }),
    };

    private static string GetVariantSignature(string textA, string? textB = null)
    {
        string combined = $"{textA} {textB}".ToLowerInvariant();
        var active = new List<string>();
        foreach (var (key, tokens) in VariantGroups)
        {
            foreach (var tok in tokens)
            {
                if (Regex.IsMatch(combined, $@"\b{Regex.Escape(tok)}\b", RegexOptions.IgnoreCase))
                {
                    active.Add(key);
                    break;
                }
            }
        }
        return active.Count == 0 ? "" : string.Join("+", active);
    }

    private static bool HasVariantMismatch(string targetContext, string candidateContext)
    {
        string t = targetContext.ToLowerInvariant();
        string c = candidateContext.ToLowerInvariant();
        foreach (var (_, tokens) in VariantGroups)
        {
            bool targetHas = false;
            bool candHas = false;
            foreach (var tok in tokens)
            {
                string pattern = $@"\b{Regex.Escape(tok)}\b";
                if (!targetHas && Regex.IsMatch(t, pattern, RegexOptions.IgnoreCase)) targetHas = true;
                if (!candHas && Regex.IsMatch(c, pattern, RegexOptions.IgnoreCase)) candHas = true;
            }
            // Two-way check: penalti bila target adalah Live tapi kandidat Studio, ATAU sebaliknya
            if (targetHas != candHas)
                return true;
        }
        return false;
    }

    private static string SplitPrimaryArtist(string artist)
    {
        if (string.IsNullOrWhiteSpace(artist)) return "";
        string cleaned = Regex.Replace(artist, @"\s+(feat\.?|ft\.?|with|x)\s+.*$", "", RegexOptions.IgnoreCase);
        var parts = cleaned.Split(new[] { ',', ';', '&', '/' }, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 ? parts[0].Trim() : cleaned.Trim();
    }

    /// <summary>Membersihkan judul & artis, mempertahankan tag penting seperti (Live)/(Acoustic) pada title, serta menghasilkan coreTitle.</summary>
    private static (string title, string artist, string coreTitle) Clean(string title, string artist, string? album = null)
    {
        var t = (title ?? "").Trim();
        var a = (artist ?? "").Trim();

        if (a.EndsWith(" - Topic", StringComparison.OrdinalIgnoreCase))
            a = a[..^8].Trim();

        t = Regex.Replace(t,
            @"[\(\[【][^\)\]】]*(official|lyric|lirik|video|audio|mv|m/v|visuali[sz]er|hd|4k|remaster(ed)?|explicit|clean|bonus|deluxe|special edition)[^\)\]】]*[\)\]】]",
            "", RegexOptions.IgnoreCase).Trim();
        t = Regex.Replace(t, @"\s*[\(\[](feat|ft|with|prod)\.?[^\)\]]*[\)\]]", "", RegexOptions.IgnoreCase).Trim();

        int dash = t.IndexOf(" - ", StringComparison.Ordinal);
        if (dash > 0)
        {
            string left = t[..dash].Trim(), right = t[(dash + 3)..].Trim();
            bool channelLike = Regex.IsMatch(a, @"vevo|records|music|official|entertainment|label|studio|production|channel|media", RegexOptions.IgnoreCase);
            if (string.IsNullOrWhiteSpace(a) || channelLike ||
                left.Contains(a, StringComparison.OrdinalIgnoreCase) ||
                a.Contains(left, StringComparison.OrdinalIgnoreCase))
            {
                a = left;
                t = right;
            }
            // Hanya buang akhiran edisi non-timing (seperti Remastered/Deluxe/Stereo), JANGAN buang Live/Acoustic/Remix dari t
            else if (Regex.IsMatch(right, @"^(remaster(ed)?|mono|stereo|from\s|ost|soundtrack|single|bonus|deluxe|explicit|clean|\b(19|20)\d{2}\b)", RegexOptions.IgnoreCase) &&
                     !Regex.IsMatch(right, @"\b(live|acoustic|akustik|stripped|remix|sped up|slowed|instrumental|karaoke|cover)\b", RegexOptions.IgnoreCase))
            {
                t = left;
            }
        }

        t = Regex.Replace(t, @"\s+(feat|ft)\.?\s.*$", "", RegexOptions.IgnoreCase).Trim();

        // coreTitle: buang sisa tanda kurung (...) dan akhiran " - ..." bila t masih memilikinya
        string core = Regex.Replace(t, @"\s*[\(\[【][^\)\]】]*[\)\]】]", "").Trim();
        int coreDash = core.IndexOf(" - ", StringComparison.Ordinal);
        if (coreDash > 0)
            core = core[..coreDash].Trim();
        if (string.IsNullOrWhiteSpace(core))
            core = t;

        // Jika judul lagu tidak menulis "(Live)" tetapi nama Album menulis "Live", sertakan pada t agar pencarian memprioritaskan versi Live
        if (!string.IsNullOrWhiteSpace(album) &&
            Regex.IsMatch(album, @"\b(live|concert|konser)\b", RegexOptions.IgnoreCase) &&
            !Regex.IsMatch(t, @"\b(live|concert|konser)\b", RegexOptions.IgnoreCase))
        {
            t = $"{core} (Live)";
        }

        return (t, a, core);
    }
}
