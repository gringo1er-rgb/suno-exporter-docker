using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;

namespace SunoExporter.Services;

public record JobRecord(
    string Id,
    string Kind,
    bool Running,
    int Current,
    int Total,
    string Message,
    List<string> OutputFiles,
    List<string> Errors,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt
);

public record FileEntryDto(
    string RelativePath,
    string Name,
    string Extension,
    long Size,
    DateTimeOffset ModifiedAt,
    bool Convertible
);

public class ExportJobService
{
    private readonly SunoApi _api = new();
    private readonly SemaphoreSlim _jobLock = new(1, 1);
    private readonly ConcurrentDictionary<string, (List<SunoApi.Clip> Clips, DateTimeOffset LoadedAt)> _clipsCache = new();
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _workspaceLocks = new();
    private readonly ConcurrentDictionary<string, SunoApi.Clip> _clipById = new();
    private List<SunoApi.Workspace> _workspacesCache = new();
    private DateTimeOffset _workspacesLoadedAt = DateTimeOffset.MinValue;
    private static readonly TimeSpan ClipsCacheTtl = TimeSpan.FromMinutes(15);

    private readonly object _stateLock = new();
    private JobRecord? _currentJob;
    private CancellationTokenSource? _currentCts;
    private readonly List<JobRecord> _history = new();

    private static readonly HttpClient NotifyHttp = new() { Timeout = TimeSpan.FromSeconds(10) };

    public static string Sanitize(string s)
    {
        foreach (var c in Path.GetInvalidFileNameChars().Append(':').Append('/').Append('\\'))
            s = s.Replace(c, '_');
        s = Regex.Replace(s, @"\s+", " ").Trim();
        return s.Length > 100 ? s[..100] : s;
    }

    public static string FileNameFor(SidecarMeta m, string pattern) => pattern switch
    {
        "title" => m.Title,
        "artist_title" => $"{m.Artist} - {m.Title}",
        _ => $"{m.Title} - {m.Artist}",
    };

    /** Résout un sous-répertoire ou fichier dans ExportFolder en bloquant toute traversée de chemin. */
    public string ResolveSafePath(string? relativePath, bool allowEmpty = true)
    {
        var root = Path.GetFullPath(Settings.Current.ExportFolder);
        Directory.CreateDirectory(root);
        var rel = (relativePath ?? "").Trim().Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(rel))
        {
            if (!allowEmpty) throw new SunoException("Chemin vide interdit.");
            return root;
        }
        var combined = Path.GetFullPath(Path.Combine(root, rel));
        var rootWithSep = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
        if (combined != root && !combined.StartsWith(rootWithSep, StringComparison.Ordinal))
            throw new SunoException("Chemin en dehors du répertoire d'export interdit.");
        return combined;
    }

    public string ToRelativePath(string fullPath)
    {
        var root = Path.GetFullPath(Settings.Current.ExportFolder);
        return Path.GetRelativePath(root, fullPath).Replace('\\', '/');
    }

    public JobRecord? CurrentJob
    {
        get { lock (_stateLock) return _currentJob; }
    }

    public List<JobRecord> History
    {
        get { lock (_stateLock) return _history.ToList(); }
    }

    public void CancelCurrentJob()
    {
        lock (_stateLock) { _currentCts?.Cancel(); }
    }

    public void InvalidateLibraryCache()
    {
        _workspacesCache = new();
        _workspacesLoadedAt = DateTimeOffset.MinValue;
        _clipsCache.Clear();
        _clipById.Clear();
    }

    // ---------- Bibliothèque Suno ----------

    public async Task<List<SunoApi.Workspace>> GetWorkspacesAsync(bool refresh = false)
    {
        if (!refresh && _workspacesCache.Count > 0 && DateTimeOffset.UtcNow - _workspacesLoadedAt < TimeSpan.FromMinutes(3))
            return _workspacesCache;
        var ws = await _api.WorkspacesAsync();
        _workspacesCache = ws;
        _workspacesLoadedAt = DateTimeOffset.UtcNow;
        return ws;
    }

    public async Task<List<SunoApi.Clip>> GetWorkspaceClipsAsync(string workspaceId, bool refresh = false, CancellationToken ct = default)
    {
        if (!refresh && _clipsCache.TryGetValue(workspaceId, out var cached)
            && DateTimeOffset.UtcNow - cached.LoadedAt < ClipsCacheTtl)
            return cached.Clips;

        var wsLock = _workspaceLocks.GetOrAdd(workspaceId, _ => new SemaphoreSlim(1, 1));
        await wsLock.WaitAsync(ct);
        try
        {
            // Double-check après acquisition du verrou (évite les rafales parallèles sur le même workspace)
            if (!refresh && _clipsCache.TryGetValue(workspaceId, out cached)
                && DateTimeOffset.UtcNow - cached.LoadedAt < ClipsCacheTtl)
                return cached.Clips;

            var list = new List<SunoApi.Clip>();
            var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var partial = false;
            try
            {
                await foreach (var batch in WorkspaceFeed.ReadAsync(
                    (cursor, token) => _api.FeedPageAsync(workspaceId, cursor, token),
                    ct,
                    pageDelay: TimeSpan.FromMilliseconds(220)))
                {
                    foreach (var clip in batch)
                    {
                        if (known.Add(clip.Id))
                        {
                            list.Add(clip);
                            _clipById[clip.Id] = clip;
                        }
                    }
                }
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests && list.Count > 0)
            {
                // Si Suno limite malgré les 6 tentatives de backoff, on conserve les pistes déjà chargées
                partial = true;
            }

            // Un résultat partiel n'est gardé en cache que 2 minutes afin de pouvoir compléter plus tard
            var stamp = partial ? DateTimeOffset.UtcNow - ClipsCacheTtl + TimeSpan.FromMinutes(2) : DateTimeOffset.UtcNow;
            _clipsCache[workspaceId] = (list, stamp);
            return list;
        }
        finally
        {
            wsLock.Release();
        }
    }

    public async Task<List<SunoApi.Clip>> SearchClipsAsync(string? workspaceId, string? query, int limit = 50, bool refresh = false, CancellationToken ct = default)
    {
        var all = new List<SunoApi.Clip>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(workspaceId))
        {
            foreach (var c in await GetWorkspaceClipsAsync(workspaceId, refresh, ct))
                if (seen.Add(c.Id)) all.Add(c);
        }
        else
        {
            var workspaces = await GetWorkspacesAsync(refresh);
            foreach (var ws in workspaces)
            {
                try
                {
                    foreach (var c in await GetWorkspaceClipsAsync(ws.Id, refresh, ct))
                        if (seen.Add(c.Id)) all.Add(c);
                }
                catch { }
            }
        }

        var q = (query ?? "").Trim();
        IEnumerable<SunoApi.Clip> filtered = all;
        if (q.Length > 0)
        {
            filtered = all.Where(c =>
                c.Title.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Artist.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Tags.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Model.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                c.Id.Equals(q, StringComparison.OrdinalIgnoreCase));
        }

        return filtered.Take(Math.Clamp(limit, 1, 3000)).ToList();
    }

    public async Task<SunoApi.Clip?> GetClipAsync(string clipId)
    {
        var fresh = await _api.ClipAsync(clipId);
        if (fresh != null)
        {
            _clipById[fresh.Id] = fresh;
            return fresh;
        }
        return _clipById.TryGetValue(clipId, out var cached) ? cached : null;
    }

    // ---------- Aperçu audio déchiffré ----------

    public async Task<string> GetOrDecryptPreviewAsync(string clipId)
    {
        var cacheDir = Path.Combine(Path.GetTempPath(), "sunoexporter-docker-preview");
        Directory.CreateDirectory(cacheDir);
        var safeId = Sanitize(clipId);
        var m4aPath = Path.Combine(cacheDir, $"preview_{safeId}.m4a");
        if (File.Exists(m4aPath) && new FileInfo(m4aPath).Length > 1024)
            return m4aPath;

        // Nettoyage léger si le cache dépasse 30 fichiers.
        try
        {
            var old = new DirectoryInfo(cacheDir).GetFiles("preview_*")
                .OrderByDescending(f => f.LastWriteTimeUtc).Skip(30);
            foreach (var f in old) try { f.Delete(); } catch { }
        }
        catch { }

        var rights = await _api.MangoRightsAsync(clipId);
        var url = MangoCrypto.MediaUrlFor(rights, clipId);
        var media = await _api.GetBytesAsync(url);
        var jwt = await ClerkAuth.AccessTokenAsync();
        var plain = MangoCrypto.DecryptMedia(rights, clipId, media, jwt);
        await File.WriteAllBytesAsync(m4aPath, plain);
        return m4aPath;
    }

    // ---------- Fichiers exportés ----------

    public List<string> ListSubdirs()
    {
        var root = Path.GetFullPath(Settings.Current.ExportFolder);
        if (!Directory.Exists(root)) return new();
        try
        {
            return new DirectoryInfo(root).EnumerateDirectories()
                .Where(d => !d.Name.StartsWith('.'))
                .Select(d => d.Name)
                .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }
        catch { return new(); }
    }

    public List<FileEntryDto> ListFiles(string? subdir = null, string? extFilter = null)
    {
        var dir = ResolveSafePath(subdir);
        var entries = ExportFiles.List(dir);
        if (!string.IsNullOrWhiteSpace(extFilter))
        {
            var norm = extFilter.StartsWith('.') ? extFilter.ToLowerInvariant() : "." + extFilter.ToLowerInvariant();
            entries = entries.Where(e => e.Extension == norm).ToList();
        }
        return entries.Select(e => new FileEntryDto(
            RelativePath: ToRelativePath(e.File.FullName),
            Name: e.File.Name,
            Extension: e.Extension,
            Size: e.File.Length,
            ModifiedAt: new DateTimeOffset(e.File.LastWriteTimeUtc, TimeSpan.Zero),
            Convertible: e.Convertible
        )).ToList();
    }

    public void DeleteFile(string relativePath)
    {
        var full = ResolveSafePath(relativePath, allowEmpty: false);
        if (File.Exists(full)) File.Delete(full);
    }

    // ---------- Pipeline Export & Conversion MP3 ----------

    private static async Task ApplyLyricsAsync(SunoApi api, SidecarMeta meta)
    {
        if (string.IsNullOrWhiteSpace(meta.ClipId)) return;
        if (meta.SynchronizedLyrics.Count == 0)
        {
            try
            {
                var cues = LyricTiming.FromAlignedResponse(await api.AlignedLyricsAsync(meta.ClipId));
                if (cues.Length > 0)
                {
                    meta.SynchronizedLyrics = cues;
                    if (string.IsNullOrWhiteSpace(meta.Lyrics))
                        meta.Lyrics = string.Join("\n", cues.Select(c => c.Text));
                    return;
                }
            }
            catch { }
        }
        if (string.IsNullOrWhiteSpace(meta.Lyrics))
        {
            var publicText = await api.PublicLyricsAsync(meta.ClipId);
            if (!string.IsNullOrWhiteSpace(publicText)) meta.Lyrics = publicText.Trim();
        }
    }

    private async Task<(string M4aPath, string TxtPath, SidecarMeta Meta)> ExportSingleRawAsync(
        SunoApi api, SunoApi.Clip clip, string targetDir)
    {
        var settings = Settings.Current;
        var fresh = clip.Duration <= 0 || string.IsNullOrWhiteSpace(clip.Lyrics) || string.IsNullOrWhiteSpace(clip.ImageUrl)
            ? await api.ClipAsync(clip.Id) ?? clip
            : clip;

        var rights = await api.MangoRightsAsync(fresh.Id);
        var url = MangoCrypto.MediaUrlFor(rights, fresh.Id);
        var media = await api.GetBytesAsync(url);
        var jwt = await ClerkAuth.AccessTokenAsync();
        var plain = MangoCrypto.DecryptMedia(rights, fresh.Id, media, jwt);

        var meta = SidecarMeta.FromClip(fresh);
        await ApplyLyricsAsync(api, meta);
        var baseName = Sanitize(FileNameFor(meta, settings.NamePattern));
        Directory.CreateDirectory(targetDir);

        var lrcPath = Path.Combine(targetDir, baseName + ".lrc");
        SidecarMeta.ImportLrc(meta, lrcPath);

        var m4aPath = Path.Combine(targetDir, baseName + ".m4a");
        var txtPath = Path.Combine(targetDir, baseName + ".txt");
        await File.WriteAllBytesAsync(m4aPath, plain);
        await File.WriteAllTextAsync(txtPath, SidecarMeta.Build(meta), new UTF8Encoding(false));
        return (m4aPath, txtPath, meta);
    }

    private async Task<(string Mp3Path, string? Warning)> ConvertSingleAsync(
        SunoApi api, string m4aPath, bool deleteSources)
    {
        var baseNoExt = Path.Combine(Path.GetDirectoryName(m4aPath)!, Path.GetFileNameWithoutExtension(m4aPath));
        var txtPath = baseNoExt + ".txt";
        var lrcPath = baseNoExt + ".lrc";

        var meta = File.Exists(txtPath) ? SidecarMeta.Parse(await File.ReadAllTextAsync(txtPath)) : new SidecarMeta();
        if (string.IsNullOrWhiteSpace(meta.Title)) meta.Title = Path.GetFileNameWithoutExtension(m4aPath);

        if (meta.SynchronizedLyrics.Count == 0 && File.Exists(lrcPath))
        {
            SidecarMeta.ImportLrc(meta, lrcPath);
            await File.WriteAllTextAsync(txtPath, SidecarMeta.Build(meta), new UTF8Encoding(false));
        }
        else if (meta.ClipId.Length > 0 &&
                 (string.IsNullOrWhiteSpace(meta.Lyrics) || meta.SynchronizedLyrics.Count == 0))
        {
            await ApplyLyricsAsync(api, meta);
            if (File.Exists(txtPath) || meta.Lyrics.Length > 0)
                await File.WriteAllTextAsync(txtPath, SidecarMeta.Build(meta), new UTF8Encoding(false));
        }

        var imgUrl = meta.ImageUrl;
        if (!imgUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(meta.ClipId))
        {
            var fresh = await api.ClipAsync(meta.ClipId);
            imgUrl = fresh?.ImageUrl ?? "";
        }

        byte[]? cover = null;
        var mime = "image/jpeg";
        string? warning = null;
        if (imgUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            var c = Cover.Download(imgUrl);
            if (c != null) { cover = c.Value.Data; mime = c.Value.Mime; }
            else warning = "pochette non récupérée";
        }

        var tmpMp3 = Path.Combine(Path.GetTempPath(), $"sunoexp-{Guid.NewGuid():N}.mp3");
        string outPath;
        try
        {
            await Task.Run(() => Ffmpeg.EncodeMp3(m4aPath, tmpMp3, null));
            var tag = Id3.Build(meta, cover, mime);
            outPath = baseNoExt + ".mp3";
            int n = 2;
            while (File.Exists(outPath)) outPath = baseNoExt + $" ({n++}).mp3";
            await using (var src = File.OpenRead(tmpMp3))
            await using (var dst = File.Create(outPath))
            {
                await dst.WriteAsync(tag);
                await src.CopyToAsync(dst);
            }
        }
        finally { try { File.Delete(tmpMp3); } catch { } }

        if (warning == null && deleteSources)
        {
            try { File.Delete(m4aPath); } catch { }
            try { if (File.Exists(txtPath)) File.Delete(txtPath); } catch { }
        }
        return (outPath, warning);
    }

    public Task<JobRecord> StartExportAsync(
        IReadOnlyList<string> clipIds,
        bool convertToMp3,
        string? subdir = null,
        bool? keepSources = null,
        bool wait = false,
        CancellationToken callerCt = default)
    {
        var effectiveSubdir = string.IsNullOrWhiteSpace(subdir) ? Settings.Current.DefaultSubdir : subdir;
        var targetDir = ResolveSafePath(effectiveSubdir);
        var deleteSources = keepSources.HasValue ? !keepSources.Value : Settings.Current.DeleteSourcesAfterConvert;
        var kind = convertToMp3 ? "export_mp3" : "export_m4a";

        return LaunchJobAsync(kind, clipIds.Count, async (jobId, update, ct) =>
        {
            var api = new SunoApi();
            var outputs = new List<string>();
            var errors = new List<string>();
            var cancelled = false;

            for (int i = 0; i < clipIds.Count; i++)
            {
                if (ct.IsCancellationRequested) { cancelled = true; break; }
                var id = clipIds[i].Trim();
                if (string.IsNullOrEmpty(id)) continue;

                var clip = _clipById.TryGetValue(id, out var cached) ? cached : await api.ClipAsync(id);
                if (clip == null)
                {
                    errors.Add($"{id}: piste introuvable");
                    continue;
                }

                update(i, clipIds.Count,
                    convertToMp3 ? $"Export & MP3 : « {clip.Title} »" : $"Export M4A : « {clip.Title} »",
                    outputs, errors);

                try
                {
                    var (m4aPath, txtPath, _) = await ExportSingleRawAsync(api, clip, targetDir);
                    if (convertToMp3)
                    {
                        update(i, clipIds.Count, $"Conversion MP3 : « {clip.Title} »", outputs, errors);
                        var (mp3Path, warn) = await ConvertSingleAsync(api, m4aPath, deleteSources);
                        outputs.Add(ToRelativePath(mp3Path));
                        if (warn != null) errors.Add($"{clip.Title}: {warn}");
                    }
                    else
                    {
                        outputs.Add(ToRelativePath(m4aPath));
                        outputs.Add(ToRelativePath(txtPath));
                    }
                }
                catch (OperationCanceledException) { cancelled = true; break; }
                catch (Exception e) { errors.Add($"{clip.Title}: {e.Message}"); }
            }

            if (outputs.Count > 0 && convertToMp3)
                await TriggerJellyfinScanIfConfiguredAsync();

            var finalMsg = cancelled
                ? "Opération annulée"
                : convertToMp3
                    ? $"Export MP3 terminé ({outputs.Count} fichier(s))"
                    : $"Export M4A terminé ({outputs.Count} fichier(s))";
            return (finalMsg, outputs, errors);
        }, wait, callerCt);
    }

    public Task<JobRecord> StartConvertAsync(
        IReadOnlyList<string> relativePaths,
        bool? keepSources = null,
        bool wait = false,
        CancellationToken callerCt = default)
    {
        var fullPaths = relativePaths.Select(p => ResolveSafePath(p, allowEmpty: false)).Where(File.Exists).ToList();
        var deleteSources = keepSources.HasValue ? !keepSources.Value : Settings.Current.DeleteSourcesAfterConvert;

        return LaunchJobAsync("convert_mp3", fullPaths.Count, async (jobId, update, ct) =>
        {
            var api = new SunoApi();
            var outputs = new List<string>();
            var errors = new List<string>();
            var cancelled = false;

            for (int i = 0; i < fullPaths.Count; i++)
            {
                if (ct.IsCancellationRequested) { cancelled = true; break; }
                var path = fullPaths[i];
                var name = Path.GetFileName(path);
                update(i, fullPaths.Count, $"Conversion MP3 : « {name} »", outputs, errors);
                try
                {
                    var (mp3Path, warn) = await ConvertSingleAsync(api, path, deleteSources);
                    outputs.Add(ToRelativePath(mp3Path));
                    if (warn != null) errors.Add($"{name}: {warn}");
                }
                catch (OperationCanceledException) { cancelled = true; break; }
                catch (Exception e) { errors.Add($"{name}: {e.Message}"); }
            }

            if (outputs.Count > 0)
                await TriggerJellyfinScanIfConfiguredAsync();

            var finalMsg = cancelled ? "Conversion annulée" : $"Conversion terminée ({outputs.Count} MP3)";
            return (finalMsg, outputs, errors);
        }, wait, callerCt);
    }

    private async Task<JobRecord> LaunchJobAsync(
        string kind,
        int total,
        Func<string, Action<int, int, string, List<string>, List<string>>, CancellationToken, Task<(string Message, List<string> Outputs, List<string> Errors)>> runner,
        bool wait,
        CancellationToken callerCt)
    {
        if (!await _jobLock.WaitAsync(0, callerCt))
            throw new SunoException("Un traitement est déjà en cours. Attendez sa fin ou annulez-le.");

        var jobId = Guid.NewGuid().ToString("N")[..12];
        var cts = new CancellationTokenSource();
        var initial = new JobRecord(jobId, kind, true, 0, total, "Démarrage…", new(), new(), DateTimeOffset.UtcNow, null);
        lock (_stateLock)
        {
            _currentJob = initial;
            _currentCts = cts;
        }

        void Update(int current, int tot, string msg, List<string> outputs, List<string> errors)
        {
            lock (_stateLock)
            {
                _currentJob = new JobRecord(jobId, kind, true, current, tot, msg,
                    outputs.ToList(), errors.ToList(), initial.StartedAt, null);
            }
        }

        var task = Task.Run(async () =>
        {
            try
            {
                var (msg, outputs, errors) = await runner(jobId, Update, cts.Token);
                var done = new JobRecord(jobId, kind, false, total, total, msg, outputs, errors, initial.StartedAt, DateTimeOffset.UtcNow);
                lock (_stateLock)
                {
                    _currentJob = done;
                    _history.Insert(0, done);
                    if (_history.Count > 25) _history.RemoveAt(_history.Count - 1);
                }
                return done;
            }
            catch (Exception e)
            {
                var failed = new JobRecord(jobId, kind, false, 0, total, $"Erreur : {e.Message}",
                    new(), new() { e.Message }, initial.StartedAt, DateTimeOffset.UtcNow);
                lock (_stateLock)
                {
                    _currentJob = failed;
                    _history.Insert(0, failed);
                    if (_history.Count > 25) _history.RemoveAt(_history.Count - 1);
                }
                return failed;
            }
            finally
            {
                lock (_stateLock)
                {
                    _currentCts?.Dispose();
                    _currentCts = null;
                }
                _jobLock.Release();
            }
        }, CancellationToken.None);

        if (wait)
            return await task.WaitAsync(callerCt);
        return initial;
    }

    private static async Task TriggerJellyfinScanIfConfiguredAsync()
    {
        var url = Environment.GetEnvironmentVariable("JELLYFIN_URL")?.TrimEnd('/');
        var key = Environment.GetEnvironmentVariable("JELLYFIN_API_KEY");
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(key)) return;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, $"{url}/Library/Refresh");
            req.Headers.TryAddWithoutValidation("X-Emby-Token", key);
            await NotifyHttp.SendAsync(req);
        }
        catch { }
    }
}
