using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Kala.Services;

/// <summary>
/// Membaca & mengontrol musik khusus dari aplikasi pemutar musik (Spotify, Apple Music, iTunes,
/// Windows Media Player, Foobar2000, MusicBee, AIMP, Tidal, Deezer, dll) melalui API SMTC,
/// serta mengabaikan browser agar video YouTube tidak ikut terdeteksi.
/// </summary>
public sealed class MediaService
{
    private static readonly HttpClient CoverHttp = CreateCoverHttpClient();
    private static readonly Dictionary<string, (BitmapSource Bmp, Color Accent)> CoverCache = new();
    private const int MaxCoverCacheEntries = 25;

    private readonly Dispatcher _ui;
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private readonly HashSet<string> _watched = new();
    private TimeSpan _basePos;
    private DateTimeOffset _baseStamp = DateTimeOffset.UtcNow;
    private DateTimeOffset _lastTimelineStamp = DateTimeOffset.MinValue;
    private DateTimeOffset _ignoreTimelineUntil = DateTimeOffset.MinValue;
    private DateTimeOffset _trackChangedAt = DateTimeOffset.MinValue;
    private int _skipBurstVersion;
    private int _trackSeq;
    private int _syncPropsCounter;

    // State deteksi perubahan album cover & pencegahan logo placeholder Spotify
    private ulong _lastSmtcThumbHash;
    private ulong _prevTrackSmtcThumbHash;
    private string _prevTrackArtist = "";
    private string _prevTrackAlbum = "";
    private bool _hasValidAlbumArt;
    private string _onlineCoverLoadingKey = "";

    private static HttpClient CreateCoverHttpClient()
    {
        var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            AutomaticDecompression = DecompressionMethods.All,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, _, _, _) => true
            }
        };
        var c = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Kala/0.4");
        return c;
    }

    private static readonly string[] IgnoredBrowserKeywords =
    {
        "chrome", "msedge", "edge", "firefox", "mozilla", "opera", "brave",
        "vivaldi", "arc", "waterfox", "thorium", "chromium", "zen", "floorp"
    };

    private static readonly string[] PreferredMusicPlayerKeywords =
    {
        "spotify", "applemusic", "itunes", "zune", "mediaplayer", "musicbee",
        "foobar", "aimp", "winamp", "tidal", "deezer", "qobuz", "dopamine",
        "cider", "amberol", "harmonoid", "groove", "wmplayer", "music", "spotube"
    };

    public event Action? Changed;

    public MediaService(Dispatcher ui) => _ui = ui;

    public bool HasMedia => _session != null && !string.IsNullOrWhiteSpace(Title);
    public string Title { get; private set; } = "";
    public string Artist { get; private set; } = "";
    public string Album { get; private set; } = "";
    public bool IsPlaying { get; private set; }
    public TimeSpan Duration { get; private set; }
    public BitmapSource? Thumbnail { get; private set; }
    public Color Accent { get; private set; } = DefaultAccent;

    public static readonly Color DefaultAccent = Color.FromRgb(0x4C, 0x93, 0xFF);

    /// <summary>Posisi lagu saat ini (diinterpolasi presisi milidetik supaya progress bar & lirik 100% sinkron).</summary>
    public TimeSpan Position
    {
        get
        {
            var p = _basePos;
            if (IsPlaying) p += DateTimeOffset.UtcNow - _baseStamp;
            if (p < TimeSpan.Zero) p = TimeSpan.Zero;
            if (Duration > TimeSpan.Zero && p > Duration) p = Duration;
            return p;
        }
    }

    public async Task InitAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        }
        catch
        {
            return; // SMTC tidak tersedia.
        }

        _manager.SessionsChanged += (_, _) => Post(Pick);
        _manager.CurrentSessionChanged += (_, _) => Post(Pick);
        Pick();
    }

    // ---------- Kontrol (Optimistic UI agar responsif & smooth 0ms) ----------

    public async void TogglePlayPause()
    {
        if (_session == null) return;
        _basePos = Position;
        _baseStamp = DateTimeOffset.UtcNow;
        IsPlaying = !IsPlaying;
        Changed?.Invoke();

        await Try(s => s.TryTogglePlayPauseAsync().AsTask());
    }

    public async void Next()
    {
        if (_session == null) return;
        _basePos = TimeSpan.Zero;
        _baseStamp = DateTimeOffset.UtcNow;
        _trackChangedAt = DateTimeOffset.UtcNow;
        int burstId = ++_skipBurstVersion;
        Changed?.Invoke();

        await Try(s => s.TrySkipNextAsync().AsTask());
        _ = FollowUpSkipOrTrackChangeAsync(burstId);
    }

    public async void Previous()
    {
        if (_session == null) return;
        _basePos = TimeSpan.Zero;
        _baseStamp = DateTimeOffset.UtcNow;
        _trackChangedAt = DateTimeOffset.UtcNow;
        int burstId = ++_skipBurstVersion;
        Changed?.Invoke();

        await Try(s => s.TrySkipPreviousAsync().AsTask());
        _ = FollowUpSkipOrTrackChangeAsync(burstId);
    }

    public async void Seek(TimeSpan position)
    {
        _basePos = position;
        _baseStamp = DateTimeOffset.UtcNow;
        _ignoreTimelineUntil = DateTimeOffset.UtcNow.AddMilliseconds(1200);
        Changed?.Invoke();
        await Try(s => s.TryChangePlaybackPositionAsync(position.Ticks).AsTask());
    }

    /// <summary>Dipanggil berkala oleh UI timer untuk memastikan posisi, durasi, artis &amp; album cover selalu sinkron.</summary>
    public void SyncTimeline()
    {
        if (_session == null) return;
        var prevDur = Duration;
        bool updated = UpdateTimeline();
        if (Math.Abs((Duration - prevDur).TotalSeconds) > 1.0 || (updated && Duration > TimeSpan.Zero))
        {
            Changed?.Invoke();
        }

        // Periksa berkala metadata & thumbnail apabila cover belum valid atau setiap ~1.6 detik
        if (!_hasValidAlbumArt || ++_syncPropsCounter >= 2)
        {
            _syncPropsCounter = 0;
            _ = UpdatePropsAsync();
        }
    }

    private async Task Try(Func<GlobalSystemMediaTransportControlsSession, Task> action)
    {
        var s = _session;
        if (s == null) return;
        try { await action(s); } catch { /* pemutar menolak perintah */ }
    }

    // ---------- Filter & Pemilihan Sesi Pemutar Musik ----------

    private void Post(Action a) => _ui.BeginInvoke(a);

    private static bool IsMusicPlayerSession(GlobalSystemMediaTransportControlsSession s)
    {
        string id;
        try { id = (s.SourceAppUserModelId ?? "").ToLowerInvariant(); }
        catch { return false; }

        if (string.IsNullOrWhiteSpace(id)) return false;

        foreach (var kw in IgnoredBrowserKeywords)
        {
            if (id.Contains(kw, StringComparison.Ordinal))
                return false;
        }

        return true;
    }

    private static bool IsPreferredMusicPlayer(GlobalSystemMediaTransportControlsSession s)
    {
        string id;
        try { id = (s.SourceAppUserModelId ?? "").ToLowerInvariant(); }
        catch { return false; }

        foreach (var kw in PreferredMusicPlayerKeywords)
        {
            if (id.Contains(kw, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    private static bool IsPlayingSession(GlobalSystemMediaTransportControlsSession s)
    {
        try
        {
            return s.GetPlaybackInfo()?.PlaybackStatus ==
                   GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch { return false; }
    }

    private void Pick()
    {
        if (_manager == null) return;

        IReadOnlyList<GlobalSystemMediaTransportControlsSession> allSessions;
        try { allSessions = _manager.GetSessions(); }
        catch { return; }

        var musicSessions = allSessions.Where(IsMusicPlayerSession).ToList();

        foreach (var s in musicSessions)
        {
            if (_watched.Add(s.SourceAppUserModelId))
                s.PlaybackInfoChanged += (sender, _) => Post(() => OnAnyPlaybackChanged(sender));
        }

        var current = _manager.GetCurrentSession();
        if (current != null && !IsMusicPlayerSession(current))
            current = null;

        GlobalSystemMediaTransportControlsSession? best = null;

        best = musicSessions.FirstOrDefault(s =>
            s.SourceAppUserModelId.Contains("spotify", StringComparison.OrdinalIgnoreCase) && IsPlayingSession(s));

        best ??= musicSessions.FirstOrDefault(s => IsPreferredMusicPlayer(s) && IsPlayingSession(s));

        if (best == null && current != null && IsPlayingSession(current))
            best = current;

        best ??= musicSessions.FirstOrDefault(IsPlayingSession);

        if (best == null && _session != null)
            best = musicSessions.FirstOrDefault(s => s.SourceAppUserModelId == _session.SourceAppUserModelId);

        best ??= musicSessions.FirstOrDefault(s =>
            s.SourceAppUserModelId.Contains("spotify", StringComparison.OrdinalIgnoreCase));

        best ??= musicSessions.FirstOrDefault(IsPreferredMusicPlayer);

        best ??= current ?? musicSessions.FirstOrDefault();

        if (best?.SourceAppUserModelId != _session?.SourceAppUserModelId)
            Attach(best);
    }

    private void OnAnyPlaybackChanged(GlobalSystemMediaTransportControlsSession sender)
    {
        if (_session != null && sender.SourceAppUserModelId == _session.SourceAppUserModelId)
        {
            UpdatePlayback();
            UpdateTimeline();
            Changed?.Invoke();
        }
        Pick();
    }

    private void Attach(GlobalSystemMediaTransportControlsSession? session)
    {
        if (_session != null)
        {
            _session.MediaPropertiesChanged -= OnPropsChanged;
            _session.TimelinePropertiesChanged -= OnTimelineChanged;
        }

        _session = session;
        _lastTimelineStamp = DateTimeOffset.MinValue;

        if (_session != null)
        {
            _session.MediaPropertiesChanged += OnPropsChanged;
            _session.TimelinePropertiesChanged += OnTimelineChanged;
        }

        _ = RefreshAllAsync();
    }

    private void OnPropsChanged(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e)
        => Post(async () =>
        {
            bool trackChanged = await UpdatePropsAsync();
            UpdatePlayback();
            UpdateTimeline();
            Changed?.Invoke();

            if (trackChanged || !_hasValidAlbumArt)
            {
                // Spotify sering memperbarui Artist, Album Cover, & TimelineProperties secara bertahap (50-2500ms) setelah MediaPropertiesChanged
                _ = FollowUpSkipOrTrackChangeAsync(++_skipBurstVersion);
            }
        });

    /// <summary>
    /// Polling aktif bertahap setelah klik Next/Prev atau ganti lagu agar perubahan Judul, Penyanyi,
    /// Durasi, dan Album Cover asli dari Spotify langsung terdeteksi tanpa jeda lama.
    /// </summary>
    private async Task FollowUpSkipOrTrackChangeAsync(int burstId)
    {
        int[] delaysMs = { 40, 110, 220, 400, 700, 1150, 1800, 2800 };
        foreach (int delay in delaysMs)
        {
            await Task.Delay(delay);
            if (burstId != _skipBurstVersion) return;
            await _ui.InvokeAsync(async () =>
            {
                if (burstId != _skipBurstVersion) return;
                await UpdatePropsAsync();
                UpdatePlayback();
                if (UpdateTimeline()) Changed?.Invoke();
            });
        }
    }

    private void OnTimelineChanged(GlobalSystemMediaTransportControlsSession s, TimelinePropertiesChangedEventArgs e)
        => Post(() => { UpdatePlayback(); UpdateTimeline(); Changed?.Invoke(); });

    private async Task RefreshAllAsync()
    {
        await UpdatePropsAsync();
        UpdatePlayback();
        UpdateTimeline();
        Changed?.Invoke();
    }

    // ---------- Pembaruan state ----------

    private void UpdatePlayback()
    {
        bool playing = _session != null && IsPlayingSession(_session);
        if (playing != IsPlaying)
        {
            _basePos = Position;
            _baseStamp = DateTimeOffset.UtcNow;
            IsPlaying = playing;
        }
    }

    /// <summary>
    /// Membaca posisi & durasi dari SMTC secara cerdas:
    /// - Mencegah lompatan waktu saat unpause apabila Spotify belum memperbarui LastUpdatedTime.
    /// - Mencegah timeline lagu lama menimpa posisi 00:00 saat lagu baru saja berganti.
    /// </summary>
    private bool UpdateTimeline()
    {
        if (_session == null) { Duration = TimeSpan.Zero; return false; }
        var now = DateTimeOffset.UtcNow;
        if (now < _ignoreTimelineUntil) return false;

        try
        {
            var tl = _session.GetTimelineProperties();
            var dur = tl.EndTime - tl.StartTime;
            var pos = tl.Position - tl.StartTime;
            var stamp = tl.LastUpdatedTime.Year > 2000 ? tl.LastUpdatedTime.ToUniversalTime() : DateTimeOffset.MinValue;
            bool stampChanged = stamp != DateTimeOffset.MinValue && stamp != _lastTimelineStamp;
            bool isInitialTimeline = _lastTimelineStamp == DateTimeOffset.MinValue;

            // Jika lagu baru saja berganti dari lagu sebelumnya (< 1400ms lalu) dan SMTC masih menyimpan posisi akhir lagu lama
            if ((now - _trackChangedAt).TotalMilliseconds < 1400 && !stampChanged && pos.TotalSeconds > 5)
            {
                return false;
            }

            bool durChanged = false;
            if (dur > TimeSpan.Zero)
            {
                durChanged = Math.Abs((Duration - dur).TotalSeconds) > 0.5;
                Duration = dur;
            }

            if (pos < TimeSpan.Zero)
                return durChanged;

            if (!IsPlaying)
            {
                // Saat dijeda (Paused), posisi diam di pos dan tidak boleh ditambah selisih waktu lama
                _basePos = pos;
                _baseStamp = now;
                if (stamp != DateTimeOffset.MinValue)
                    _lastTimelineStamp = stamp;
                return stampChanged || durChanged;
            }

            // Saat sedang diputar (Playing):
            // Perbarui _basePos & _baseStamp bila SMTC mengirim snapshot baru, saat inisialisasi awal,
            // atau bila pemutar memperbarui Position secara langsung tanpa mengubah LastUpdatedTime.
            bool noStampValidPos = stamp == DateTimeOffset.MinValue && (pos > TimeSpan.Zero || _basePos == TimeSpan.Zero);
            if (stampChanged || isInitialTimeline || noStampValidPos)
            {
                _lastTimelineStamp = stamp;
                _basePos = pos;
                var age = now - stamp;
                var maxAge = isInitialTimeline ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(15);
                _baseStamp = stamp != DateTimeOffset.MinValue && age >= TimeSpan.FromSeconds(-1) && age < maxAge
                    ? stamp
                    : now;
                return true;
            }

            return durChanged;
        }
        catch { }

        return false;
    }

    private async Task<bool> UpdatePropsAsync()
    {
        var s = _session;

        if (s == null)
        {
            Title = Artist = Album = "";
            Thumbnail = null;
            Accent = DefaultAccent;
            IsPlaying = false;
            _hasValidAlbumArt = false;
            _lastSmtcThumbHash = 0;
            return false;
        }

        GlobalSystemMediaTransportControlsSessionMediaProperties props;
        try { props = await s.TryGetMediaPropertiesAsync(); }
        catch { return false; }
        if (props == null) return false;

        string title = (props.Title ?? "").Trim();
        string artist = (props.Artist ?? "").Trim();
        string album = (props.AlbumTitle ?? "").Trim();

        bool hadPreviousTrack = !string.IsNullOrWhiteSpace(Title);
        bool titleChanged = !string.Equals(title, Title, StringComparison.Ordinal);
        bool artistChanged = !string.Equals(artist, Artist, StringComparison.Ordinal);
        bool albumChanged = !string.Equals(album, Album, StringComparison.Ordinal);
        bool trackChanged = titleChanged || artistChanged;

        if (titleChanged && hadPreviousTrack)
        {
            _prevTrackSmtcThumbHash = _lastSmtcThumbHash;
            _prevTrackArtist = Artist;
            _prevTrackAlbum = Album;
            _hasValidAlbumArt = false;
            _trackChangedAt = DateTimeOffset.UtcNow;
            _basePos = TimeSpan.Zero;
            _baseStamp = DateTimeOffset.UtcNow;
            Duration = TimeSpan.Zero;
            ++_trackSeq;
        }
        else if (trackChanged && !hadPreviousTrack)
        {
            _lastTimelineStamp = DateTimeOffset.MinValue;
            _basePos = TimeSpan.Zero;
            _baseStamp = DateTimeOffset.UtcNow;
            Duration = TimeSpan.Zero;
            ++_trackSeq;
        }

        Title = title;
        Artist = artist;
        Album = album;

        string cacheKey = GetCoverCacheKey(title, artist);

        if (trackChanged || albumChanged)
        {
            UpdateTimeline();

            // Jika lagu ini sudah pernah dimuat album cover aslinya di cache, langsung tampilkan instan (0ms)
            if (titleChanged && !string.IsNullOrWhiteSpace(title))
            {
                lock (CoverCache)
                {
                    if (CoverCache.TryGetValue(cacheKey, out var cached))
                    {
                        Thumbnail = cached.Bmp;
                        Accent = cached.Accent;
                        _hasValidAlbumArt = true;
                    }
                    else
                    {
                        // Jangan biarkan cover lagu lama atau logo Spotify tampil
                        Thumbnail = null;
                        Accent = DefaultAccent;
                    }
                }
            }

            // Segera beri tahu UI agar Judul & Penyanyi berubah instan tanpa menunggu stream gambar selesai
            Changed?.Invoke();
        }

        int currentTrackSeq = _trackSeq;

        // Selalu evaluasi thumbnail dari SMTC (jangan hanya saat trackChanged, karena Spotify sering mengirim
        // logo Spotify terlebih dahulu lalu menggantinya dengan album cover asli beberapa ratus milidetik kemudian)
        if (props.Thumbnail != null)
        {
            var (bmp, hash, skippedDecode) = await LoadThumbnailWithHashAsync(
                props.Thumbnail,
                _lastSmtcThumbHash,
                _hasValidAlbumArt && !titleChanged);

            if (currentTrackSeq != _trackSeq) return trackChanged;

            if (!skippedDecode && bmp != null)
            {
                bool isLogoPlaceholder = ColorUtil.IsLikelyAppLogoPlaceholder(bmp);

                bool differentSongSource = !string.Equals(artist, _prevTrackArtist, StringComparison.OrdinalIgnoreCase) ||
                                           (!string.IsNullOrWhiteSpace(album) && !string.IsNullOrWhiteSpace(_prevTrackAlbum) &&
                                            !string.Equals(album, _prevTrackAlbum, StringComparison.OrdinalIgnoreCase));
                bool isStaleFromPrevTrack = hash != 0 &&
                                            hash == _prevTrackSmtcThumbHash &&
                                            differentSongSource &&
                                            (DateTimeOffset.UtcNow - _trackChangedAt).TotalSeconds < 3.0;

                _lastSmtcThumbHash = hash;

                if (!isLogoPlaceholder && !isStaleFromPrevTrack)
                {
                    var accent = ColorUtil.AccentFrom(bmp);
                    Thumbnail = bmp;
                    Accent = accent;
                    _hasValidAlbumArt = true;

                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        lock (CoverCache)
                        {
                            if (CoverCache.Count >= MaxCoverCacheEntries)
                                CoverCache.Clear();
                            CoverCache[cacheKey] = (bmp, accent);
                        }
                    }

                    Changed?.Invoke();
                    return trackChanged;
                }
            }
            else if (skippedDecode && _hasValidAlbumArt)
            {
                return trackChanged;
            }
        }

        // Jika sampai di sini, SMTC belum mengirim cover asli (masih null, masih cover lagu lama, atau hanya logo Spotify).
        // Ambil cover resmi dari iTunes / Deezer API secara paralel agar tidak pernah mentok di logo Spotify.
        if (!_hasValidAlbumArt && !string.IsNullOrWhiteSpace(title))
        {
            _ = EnsureOnlineCoverFallbackAsync(title, artist, currentTrackSeq);
        }

        return trackChanged;
    }

    private static string GetCoverCacheKey(string title, string artist) =>
        $"{title.Trim().ToLowerInvariant()}|{artist.Trim().ToLowerInvariant()}";

    private async Task EnsureOnlineCoverFallbackAsync(string title, string artist, int expectedTrackSeq)
    {
        string key = GetCoverCacheKey(title, artist);
        lock (CoverCache)
        {
            if (CoverCache.TryGetValue(key, out var cached))
            {
                Post(() =>
                {
                    if (expectedTrackSeq != _trackSeq) return;
                    Thumbnail = cached.Bmp;
                    Accent = cached.Accent;
                    _hasValidAlbumArt = true;
                    Changed?.Invoke();
                });
                return;
            }
        }

        if (_onlineCoverLoadingKey == key) return;
        _onlineCoverLoadingKey = key;

        try
        {
            // Beri waktu singkat 160ms bagi SMTC lokal; jika SMTC sudah berhasil memuat cover asli, batalkan request online
            await Task.Delay(160);
            if (expectedTrackSeq != _trackSeq || _hasValidAlbumArt) return;

            var bmp = await FetchOnlineCoverArtAsync(title, artist);
            if (bmp == null || expectedTrackSeq != _trackSeq) return;

            var accent = ColorUtil.AccentFrom(bmp);
            lock (CoverCache)
            {
                if (CoverCache.Count >= MaxCoverCacheEntries)
                    CoverCache.Clear();
                CoverCache[key] = (bmp, accent);
            }

            Post(() =>
            {
                if (expectedTrackSeq != _trackSeq || _hasValidAlbumArt) return;
                Thumbnail = bmp;
                Accent = accent;
                _hasValidAlbumArt = true;
                Changed?.Invoke();
            });
        }
        catch { }
        finally
        {
            if (_onlineCoverLoadingKey == key)
                _onlineCoverLoadingKey = "";
        }
    }

    private static async Task<BitmapSource?> FetchOnlineCoverArtAsync(string title, string artist)
    {
        string cleanTitle = title.Trim();
        string cleanArtist = artist.Trim();
        string query = string.IsNullOrWhiteSpace(cleanArtist) ? cleanTitle : $"{cleanArtist} {cleanTitle}";

        // 1. Coba iTunes Search API
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3.5));
            string url = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(query)}&entity=song&limit=4";
            using var resp = await CoverHttp.GetAsync(url, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                if (doc.RootElement.TryGetProperty("results", out var results) && results.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in results.EnumerateArray())
                    {
                        if (item.TryGetProperty("artworkUrl100", out var artProp) && artProp.ValueKind == JsonValueKind.String)
                        {
                            string? artUrl = artProp.GetString();
                            if (!string.IsNullOrWhiteSpace(artUrl))
                            {
                                artUrl = artUrl.Replace("100x100bb", "300x300bb");
                                var bmp = await DownloadBitmapAsync(artUrl, cts.Token);
                                if (bmp != null) return bmp;
                            }
                        }
                    }
                }
            }
        }
        catch { }

        // 2. Fallback ke Deezer Search API
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3.5));
            string url = $"https://api.deezer.com/search?q={Uri.EscapeDataString(query)}&limit=4";
            using var resp = await CoverHttp.GetAsync(url, cts.Token);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                if (doc.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in data.EnumerateArray())
                    {
                        if (item.TryGetProperty("album", out var alb) && alb.ValueKind == JsonValueKind.Object)
                        {
                            string? artUrl = null;
                            if (alb.TryGetProperty("cover_medium", out var cm) && cm.ValueKind == JsonValueKind.String)
                                artUrl = cm.GetString();
                            else if (alb.TryGetProperty("cover", out var c) && c.ValueKind == JsonValueKind.String)
                                artUrl = c.GetString();

                            if (!string.IsNullOrWhiteSpace(artUrl))
                            {
                                var bmp = await DownloadBitmapAsync(artUrl, cts.Token);
                                if (bmp != null) return bmp;
                            }
                        }
                    }
                }
            }
        }
        catch { }

        return null;
    }

    private static async Task<BitmapSource?> DownloadBitmapAsync(string url, CancellationToken ct)
    {
        try
        {
            using var resp = await CoverHttp.GetAsync(url, ct);
            if (!resp.IsSuccessStatusCode) return null;
            byte[] bytes = await resp.Content.ReadAsByteArrayAsync(ct);
            if (bytes.Length < 128) return null;

            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 200;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static async Task<(BitmapSource? Bmp, ulong Hash, bool SkippedDecode)> LoadThumbnailWithHashAsync(
        IRandomAccessStreamReference reference,
        ulong previousHash,
        bool canSkipIfSameHash)
    {
        try
        {
            using var ras = await reference.OpenReadAsync();
            using var input = ras.AsStreamForRead();
            using var ms = new MemoryStream();
            await input.CopyToAsync(ms);
            byte[] bytes = ms.ToArray();
            if (bytes.Length < 64) return (null, 0, false);

            ulong hash = ComputeFnv1aHash(bytes);
            if (canSkipIfSameHash && previousHash != 0 && hash == previousHash)
            {
                return (null, hash, true);
            }

            using var decodeStream = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 200;
            bmp.StreamSource = decodeStream;
            bmp.EndInit();
            bmp.Freeze();
            return (bmp, hash, false);
        }
        catch
        {
            return (null, 0, false);
        }
    }

    private static ulong ComputeFnv1aHash(byte[] data)
    {
        ulong hash = 14695981039346656037UL;
        int step = Math.Max(1, data.Length / 512);
        for (int i = 0; i < data.Length; i += step)
        {
            hash ^= data[i];
            hash *= 1099511628211UL;
        }
        hash ^= (ulong)data.Length;
        hash *= 1099511628211UL;
        return hash;
    }
}
