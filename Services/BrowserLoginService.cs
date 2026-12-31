using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace SunoExporter.Services;

public record BrowserLoginStatus(
    bool Available,
    string State,
    string Message,
    bool Running,
    string? CurrentUrl,
    int Width,
    int Height
);

/**
 * Lance à la demande un vrai navigateur Chromium dans un écran virtuel Xvfb + openbox + x11vnc
 * affiché dans l'interface Web via noVNC (sur le même port HTTP/WebSocket), et capture automatiquement
 * le cookie __session dès que l'utilisateur a terminé sa connexion (e-mail/mot de passe, Google,
 * Apple, Discord, Microsoft, 2FA, etc.).
 */
public class BrowserLoginService : IAsyncDisposable
{
    private const string DisplayName = ":99";
    private const int ScreenWidth = 1280;
    private const int ScreenHeight = 820;
    private static readonly TimeSpan SessionTimeout = TimeSpan.FromMinutes(10);

    private readonly ExportJobService _jobs;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly object _statusLock = new();

    private Process? _xvfb;
    private Process? _wm;
    private Process? _vnc;
    private Process? _browser;
    private CancellationTokenSource? _sessionCts;
    private Task? _monitorTask;

    private int _vncPort;
    private int _cdpPort;
    private string _state = "idle";
    private string _message = "Prêt pour la connexion interactive.";
    private string? _currentUrl;

    public BrowserLoginService(ExportJobService jobs)
    {
        _jobs = jobs;
    }

    public static string ProfileDir => Path.Combine(Settings.DataDir, "browser-profile");

    public static bool IsAvailable =>
        FindExecutable("Xvfb") != null
        && FindExecutable("x11vnc") != null
        && FindChromiumExecutable() != null;

    public BrowserLoginStatus GetStatus()
    {
        lock (_statusLock)
        {
            var running = _browser is { HasExited: false } && _vnc is { HasExited: false };
            return new BrowserLoginStatus(
                Available: IsAvailable,
                State: _state,
                Message: _message,
                Running: running,
                CurrentUrl: _currentUrl,
                Width: ScreenWidth,
                Height: ScreenHeight
            );
        }
    }

    private void SetStatus(string state, string message, string? currentUrl = null)
    {
        lock (_statusLock)
        {
            _state = state;
            _message = message;
            if (currentUrl != null) _currentUrl = currentUrl;
            else if (state is "idle" or "connected" or "error") _currentUrl = null;
        }
    }

    public async Task<BrowserLoginStatus> StartAsync(bool clearProfile = false, CancellationToken ct = default)
    {
        await _lifecycleLock.WaitAsync(ct);
        try
        {
            if (!IsAvailable)
            {
                SetStatus("error", "Navigateur intégré indisponible dans cet environnement (utilisez la saisie du cookie __session).");
                return GetStatus();
            }

            await StopInternalAsync();

            var previousSession = Settings.Current.HasPersistentClient ? ClerkAuth.SessionCookie : null;
            if (clearProfile && Directory.Exists(ProfileDir))
            {
                try { Directory.Delete(ProfileDir, recursive: true); } catch { }
                previousSession = null;
            }

            Directory.CreateDirectory(ProfileDir);
            Directory.CreateDirectory("/tmp/browser-cache");
            CleanStaleLocks();

            SetStatus("starting", "Démarrage du navigateur sécurisé…");

            var xvfbPath = FindExecutable("Xvfb")!;
            var wmPath = FindExecutable("openbox");
            var vncPath = FindExecutable("x11vnc")!;
            var chromiumPath = FindChromiumExecutable()!;

            // 1. Écran virtuel Xvfb
            _xvfb = StartChild(xvfbPath,
                $"{DisplayName} -screen 0 {ScreenWidth}x{ScreenHeight}x24 -ac +extension GLX +render -noreset",
                extraEnv: null);
            if (!await WaitForFileAsync("/tmp/.X11-unix/X99", TimeSpan.FromSeconds(5), ct))
            {
                await StopInternalAsync();
                SetStatus("error", "Impossible de démarrer l'écran virtuel (Xvfb).");
                return GetStatus();
            }

            var displayEnv = new Dictionary<string, string>
            {
                ["DISPLAY"] = DisplayName,
                ["XDG_CACHE_HOME"] = "/tmp/browser-cache",
            };

            // 2. Gestionnaire de fenêtres léger (gère plein écran et popups OAuth Google/Apple/Discord)
            if (wmPath != null)
            {
                _wm = StartChild(wmPath, "", displayEnv);
                await Task.Delay(250, ct);
            }

            // 3. Serveur VNC local (écoute uniquement sur 127.0.0.1)
            _vncPort = PickFreePort();
            _vnc = StartChild(vncPath,
                $"-display {DisplayName} -localhost -rfbport {_vncPort} -shared -forever -nopw -noxdamage -xkb -wait 15 -defer 15",
                displayEnv);
            if (!await WaitForTcpPortAsync(_vncPort, TimeSpan.FromSeconds(6), ct))
            {
                await StopInternalAsync();
                SetStatus("error", "Impossible de démarrer le flux d'affichage (x11vnc).");
                return GetStatus();
            }

            // 4. Chromium standard (sans drapeau d'automatisation) sur suno.com/sign-in
            _cdpPort = PickFreePort();
            var chromiumArgs = new[]
            {
                "--no-sandbox",
                "--disable-dev-shm-usage",
                "--disable-gpu",
                "--no-first-run",
                "--no-default-browser-check",
                "--disable-background-mode",
                "--disable-features=DialMediaRouteProvider",
                "--password-store=basic",
                $"--remote-debugging-port={_cdpPort}",
                $"--user-data-dir={ProfileDir}",
                "--window-position=0,0",
                $"--window-size={ScreenWidth},{ScreenHeight}",
                "--start-maximized",
                "https://suno.com/sign-in",
            };
            _browser = StartChild(chromiumPath, chromiumArgs, displayEnv);

            _sessionCts = new CancellationTokenSource(SessionTimeout);
            var token = _sessionCts.Token;
            var browserProc = _browser;
            var cdpPort = _cdpPort;
            var ignoredCookie = string.IsNullOrEmpty(previousSession) ? null : previousSession;

            SetStatus("ready", "Connectez-vous à Suno (E-mail / Mot de passe, Google, Apple, Discord…)", "https://suno.com/sign-in");
            _monitorTask = Task.Run(() => MonitorLoginLoopAsync(browserProc, cdpPort, ignoredCookie, token), CancellationToken.None);

            return GetStatus();
        }
        catch (Exception ex)
        {
            await StopInternalAsync();
            SetStatus("error", $"Échec du démarrage du navigateur : {ex.Message}");
            return GetStatus();
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync();
            lock (_statusLock)
            {
                if (_state != "connected")
                {
                    _state = "idle";
                    _message = "Navigateur fermé.";
                    _currentUrl = null;
                }
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task ClearProfileAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync();
            if (Directory.Exists(ProfileDir))
                Directory.Delete(ProfileDir, recursive: true);
            SetStatus("idle", "Profil navigateur effacé.");
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task<bool> NavigateToSignInAsync(CancellationToken ct = default)
    {
        int port;
        lock (_statusLock) { port = _cdpPort; }
        if (port <= 0) return false;
        try
        {
            var wsUrl = await TryResolveBrowserWsUrlAsync(port, ct);
            if (wsUrl == null) return false;
            using var ws = new ClientWebSocket();
            ws.Options.Proxy = null;
            await ws.ConnectAsync(new Uri(wsUrl), ct);
            var targets = await CdpCallAsync(ws, 1, "Target.getTargets", null, ct);
            if (targets?.TryGetProperty("targetInfos", out var arr) == true && arr.ValueKind == JsonValueKind.Array)
            {
                string? targetId = null;
                foreach (var t in arr.EnumerateArray())
                {
                    if (t.TryGetProperty("type", out var type) && type.GetString() == "page"
                        && t.TryGetProperty("targetId", out var tid))
                    {
                        targetId = tid.GetString();
                        break;
                    }
                }
                if (targetId != null)
                {
                    var attach = await CdpCallAsync(ws, 2, "Target.attachToTarget",
                        new { targetId, flatten = true }, ct);
                    var sessionId = attach?.TryGetProperty("sessionId", out var sid) == true ? sid.GetString() : null;
                    if (!string.IsNullOrEmpty(sessionId))
                    {
                        await CdpCallAsync(ws, 3, "Page.navigate", new { url = "https://suno.com/sign-in" }, ct, sessionId);
                        return true;
                    }
                }
            }
            await CdpCallAsync(ws, 4, "Target.createTarget", new { url = "https://suno.com/sign-in" }, ct);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /** Proxy WebSocket bidirectionnel (/api/login-browser/ws) <-> TCP 127.0.0.1:<_vncPort> pour noVNC. */
    public async Task ProxyVncWebSocketAsync(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await ctx.Response.WriteAsync("Requête WebSocket attendue.");
            return;
        }

        int vncPort;
        lock (_statusLock) { vncPort = _vncPort; }
        if (vncPort <= 0 || _vnc is not { HasExited: false })
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await ctx.Response.WriteAsync("Aucune session navigateur active.");
            return;
        }

        var requestedProto = ctx.WebSockets.WebSocketRequestedProtocols.FirstOrDefault();
        using var ws = requestedProto != null
            ? await ctx.WebSockets.AcceptWebSocketAsync(requestedProto)
            : await ctx.WebSockets.AcceptWebSocketAsync();

        using var tcp = new TcpClient { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, vncPort, ctx.RequestAborted);
        }
        catch
        {
            if (ws.State == WebSocketState.Open)
                await ws.CloseAsync(WebSocketCloseStatus.EndpointUnavailable, "VNC indisponible", CancellationToken.None);
            return;
        }

        using var stream = tcp.GetStream();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(
            ctx.RequestAborted,
            _sessionCts?.Token ?? CancellationToken.None);
        var ct = linked.Token;

        var wsToTcp = Task.Run(async () =>
        {
            var buf = new byte[65536];
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var res = await ws.ReceiveAsync(buf, ct);
                    if (res.MessageType == WebSocketMessageType.Close) break;
                    if (res.Count > 0)
                        await stream.WriteAsync(buf.AsMemory(0, res.Count), ct);
                }
            }
            catch { }
            finally { try { linked.Cancel(); } catch { } }
        }, CancellationToken.None);

        var tcpToWs = Task.Run(async () =>
        {
            var buf = new byte[65536];
            try
            {
                while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    var n = await stream.ReadAsync(buf, ct);
                    if (n <= 0) break;
                    await ws.SendAsync(buf.AsMemory(0, n), WebSocketMessageType.Binary, true, ct);
                }
            }
            catch { }
            finally { try { linked.Cancel(); } catch { } }
        }, CancellationToken.None);

        await Task.WhenAny(wsToTcp, tcpToWs);
        try { linked.Cancel(); } catch { }
        try { tcp.Close(); } catch { }
        if (ws.State == WebSocketState.Open)
        {
            try { await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None); }
            catch { }
        }
        await Task.WhenAll(wsToTcp, tcpToWs);
    }

    // ---------- Surveillance CDP & capture automatique du cookie __session ----------

    private async Task MonitorLoginLoopAsync(Process browserProc, int cdpPort, string? ignoredCookie, CancellationToken ct)
    {
        var rejected = new HashSet<string>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(ignoredCookie)) rejected.Add(ignoredCookie);

        try
        {
            string? wsUrl = null;
            var deadline = DateTimeOffset.UtcNow.AddSeconds(25);
            while (DateTimeOffset.UtcNow < deadline && !ct.IsCancellationRequested)
            {
                if (browserProc.HasExited)
                {
                    SetStatus("error", "Le navigateur s'est arrêté de façon inattendue au démarrage.");
                    await SafeStopAfterMonitorAsync();
                    return;
                }
                wsUrl = await TryResolveBrowserWsUrlAsync(cdpPort, ct);
                if (wsUrl != null) break;
                await Task.Delay(250, ct);
            }

            if (wsUrl == null)
            {
                SetStatus("error", "Impossible de se connecter à l'interface DevTools de Chromium.");
                await SafeStopAfterMonitorAsync();
                return;
            }

            using var ws = new ClientWebSocket();
            ws.Options.Proxy = null;
            await ws.ConnectAsync(new Uri(wsUrl), ct);

            var nextId = 1;
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                if (browserProc.HasExited)
                {
                    SetStatus("idle", "Navigateur fermé avant la fin de la connexion.");
                    await SafeStopAfterMonitorAsync();
                    return;
                }

                // Suivi léger de l'URL active pour informer l'utilisateur
                string? activeUrl = null;
                try
                {
                    var targetsRes = await CdpCallAsync(ws, nextId++, "Target.getTargets", null, ct);
                    activeUrl = PickInterestingPageUrl(targetsRes);
                    if (activeUrl != null)
                    {
                        lock (_statusLock)
                        {
                            if (_state == "ready") _currentUrl = activeUrl;
                        }
                    }
                }
                catch { }

                // Lecture des cookies via Storage.getCookies (couvre tous les onglets, popups OAuth et auth.suno.com)
                string? candidate = null;
                JsonElement? lastCookiesSnapshot = null;
                try
                {
                    var cookiesRes = await CdpCallAsync(ws, nextId++, "Storage.getCookies", null, ct);
                    lastCookiesSnapshot = cookiesRes;
                    candidate = ExtractValidSunoSessionCookie(cookiesRes);
                }
                catch { }

                // Repli via Target.attachToTarget + Network.getCookies si nécessaire
                if (candidate == null)
                {
                    try
                    {
                        (candidate, var pageCookies) = await TryGetCookiesViaPageTargetAsync(ws, () => nextId++, ct);
                        if (pageCookies != null) lastCookiesSnapshot = pageCookies;
                    }
                    catch { }
                }

                if (candidate != null && !rejected.Contains(candidate))
                {
                    SetStatus("verifying", "Session Suno détectée, vérification et sauvegarde permanente…", activeUrl);
                    try
                    {
                        using var verifyCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        verifyCts.CancelAfter(TimeSpan.FromSeconds(20));
                        var ok = await SunoApi.VerifySessionAsync(candidate, verifyCts.Token);
                        if (ok)
                        {
                            // Laisse 1,5s à Chromium pour finaliser les cookies post-connexion (__client sur auth.suno.com)
                            await Task.Delay(1500, ct);
                            try
                            {
                                var freshCookies = await CdpCallAsync(ws, nextId++, "Storage.getCookies", null, ct);
                                if (freshCookies != null) lastCookiesSnapshot = freshCookies;
                                var latestSession = ExtractValidSunoSessionCookie(freshCookies);
                                if (!string.IsNullOrEmpty(latestSession)) candidate = latestSession;
                            }
                            catch { }

                            var (clerkHost, clerkCookies, clerkExp) = ExtractClerkClientCookies(lastCookiesSnapshot);
                            var claims = ClerkAuth.DecodeJwt(candidate);
                            var s = Settings.Current;
                            s.SessionCookie = candidate;
                            if (clerkCookies.Count > 0)
                            {
                                s.ClerkCookies = clerkCookies;
                                s.ClerkHost = clerkHost;
                                s.ClerkExpiresAt = clerkExp;
                            }
                            if (!string.IsNullOrEmpty(claims?.Sid))
                                s.ClerkSessionId = claims.Sid;
                            var label = ClerkAuth.FormatAccountLabel(claims);
                            if (!string.IsNullOrEmpty(label))
                                s.AccountLabel = label;
                            s.LastRefreshAt = DateTimeOffset.UtcNow.ToString("O");
                            s.Save();

                            ClerkAuth.Invalidate();
                            _jobs.InvalidateLibraryCache();

                            // Fermeture propre de Chromium via CDP Browser.close pour flusher SQLite (/data/browser-profile)
                            try { await CdpCallAsync(ws, nextId++, "Browser.close", null, ct); } catch { }
                            try { browserProc.WaitForExit(4000); } catch { }

                            SetStatus("connected", clerkCookies.Count > 0
                                ? "Connecté à Suno avec renouvellement automatique permanent !"
                                : "Connecté à Suno ! Fermeture du navigateur…");
                            await SafeStopAfterMonitorAsync();
                            return;
                        }
                        rejected.Add(candidate);
                        SetStatus("ready", "En attente de la fin de la connexion sur Suno…", activeUrl);
                    }
                    catch when (!ct.IsCancellationRequested)
                    {
                        SetStatus("ready", "Connexion en cours… terminez l'authentification dans la fenêtre.", activeUrl);
                    }
                }

                await Task.Delay(1000, ct);
            }
        }
        catch (OperationCanceledException)
        {
            lock (_statusLock)
            {
                if (_state is "starting" or "ready" or "verifying")
                {
                    _state = "idle";
                    _message = "Session navigateur expirée ou annulée.";
                    _currentUrl = null;
                }
            }
            await SafeStopAfterMonitorAsync();
        }
        catch (Exception ex)
        {
            SetStatus("error", $"Erreur de surveillance : {ex.Message}");
            await SafeStopAfterMonitorAsync();
        }
    }

    private async Task SafeStopAfterMonitorAsync()
    {
        if (!await _lifecycleLock.WaitAsync(TimeSpan.FromSeconds(5))) return;
        try { await StopInternalAsync(); }
        finally { _lifecycleLock.Release(); }
    }

    private static string? PickInterestingPageUrl(JsonElement? targetsRes)
    {
        if (targetsRes is not { ValueKind: JsonValueKind.Object } root) return null;
        if (!root.TryGetProperty("targetInfos", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        string? fallback = null;
        foreach (var t in arr.EnumerateArray())
        {
            if (t.TryGetProperty("type", out var type) && type.GetString() != "page") continue;
            var url = t.TryGetProperty("url", out var u) ? u.GetString() : null;
            if (string.IsNullOrWhiteSpace(url) || url.StartsWith("about:", StringComparison.Ordinal)) continue;
            if (url.Contains("google.com", StringComparison.OrdinalIgnoreCase)
                || url.Contains("apple.com", StringComparison.OrdinalIgnoreCase)
                || url.Contains("discord.com", StringComparison.OrdinalIgnoreCase)
                || url.Contains("microsoft", StringComparison.OrdinalIgnoreCase))
                return url;
            fallback ??= url;
        }
        return fallback;
    }

    private static string? ExtractValidSunoSessionCookie(JsonElement? result)
    {
        if (result is not { ValueKind: JsonValueKind.Object } root) return null;
        if (!root.TryGetProperty("cookies", out var arr) || arr.ValueKind != JsonValueKind.Array) return null;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var c in arr.EnumerateArray())
        {
            var name = c.TryGetProperty("name", out var n) ? n.GetString() : null;
            if (name != "__session") continue;
            var domain = c.TryGetProperty("domain", out var d) ? d.GetString() ?? "" : "";
            var host = domain.TrimStart('.');
            if (!host.Equals("suno.com", StringComparison.OrdinalIgnoreCase)) continue;
            if (c.TryGetProperty("secure", out var sec) && sec.ValueKind == JsonValueKind.False) continue;
            var val = c.TryGetProperty("value", out var v) ? v.GetString() : null;
            var (token, _) = ClerkAuth.ParseSessionInput(val, now);
            if (token != null) return token;
        }
        return null;
    }

    private static (string Host, Dictionary<string, string> Cookies, long ExpiresAt) ExtractClerkClientCookies(JsonElement? result)
    {
        var cookies = new Dictionary<string, string>(StringComparer.Ordinal);
        var host = "auth.suno.com";
        long maxExp = 0;

        if (result is not { ValueKind: JsonValueKind.Object } root) return (host, cookies, maxExp);
        if (!root.TryGetProperty("cookies", out var arr) || arr.ValueKind != JsonValueKind.Array) return (host, cookies, maxExp);

        foreach (var c in arr.EnumerateArray())
        {
            var domain = (c.TryGetProperty("domain", out var d) ? d.GetString() ?? "" : "").TrimStart('.');
            var isAuthHost = domain.Equals("auth.suno.com", StringComparison.OrdinalIgnoreCase)
                || domain.Equals("clerk.suno.com", StringComparison.OrdinalIgnoreCase);
            if (!isAuthHost) continue;

            var name = c.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var val = c.TryGetProperty("value", out var v) ? v.GetString() ?? "" : "";
            if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(val)) continue;

            var keep = (name.StartsWith("__client", StringComparison.Ordinal) && !name.StartsWith("__client_uat", StringComparison.Ordinal))
                || name.Equals("sessionid", StringComparison.OrdinalIgnoreCase);
            if (!keep) continue;

            cookies[name] = val;
            if (domain.Equals("auth.suno.com", StringComparison.OrdinalIgnoreCase))
                host = "auth.suno.com";
            else if (cookies.Count == 1)
                host = domain;

            if (name.StartsWith("__client", StringComparison.Ordinal)
                && c.TryGetProperty("expires", out var expEl)
                && expEl.TryGetDouble(out var expDouble) && expDouble > maxExp)
                maxExp = (long)expDouble;
        }

        return (host, cookies, maxExp);
    }

    private static async Task<(string? Session, JsonElement? Cookies)> TryGetCookiesViaPageTargetAsync(ClientWebSocket ws, Func<int> nextId, CancellationToken ct)
    {
        var targets = await CdpCallAsync(ws, nextId(), "Target.getTargets", null, ct);
        if (targets is not { ValueKind: JsonValueKind.Object } root
            || !root.TryGetProperty("targetInfos", out var arr)
            || arr.ValueKind != JsonValueKind.Array)
            return (null, null);

        foreach (var t in arr.EnumerateArray())
        {
            if (t.TryGetProperty("type", out var type) && type.GetString() != "page") continue;
            var url = t.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
            if (!url.Contains("suno.com", StringComparison.OrdinalIgnoreCase)) continue;
            var targetId = t.TryGetProperty("targetId", out var tid) ? tid.GetString() : null;
            if (string.IsNullOrEmpty(targetId)) continue;

            var attach = await CdpCallAsync(ws, nextId(), "Target.attachToTarget",
                new { targetId, flatten = true }, ct);
            var sessionId = attach?.TryGetProperty("sessionId", out var sid) == true ? sid.GetString() : null;
            if (string.IsNullOrEmpty(sessionId)) continue;

            try
            {
                var cookies = await CdpCallAsync(ws, nextId(), "Network.getCookies",
                    new { urls = new[] { "https://suno.com", "https://auth.suno.com", "https://clerk.suno.com" } }, ct, sessionId);
                var found = ExtractValidSunoSessionCookie(cookies);
                if (found != null) return (found, cookies);
            }
            finally
            {
                try { await CdpCallAsync(ws, nextId(), "Target.detachFromTarget", new { sessionId }, ct); } catch { }
            }
        }
        return (null, null);
    }

    private static async Task<JsonElement?> CdpCallAsync(
        ClientWebSocket ws, int id, string method, object? parameters, CancellationToken ct, string? sessionId = null)
    {
        var payload = new Dictionary<string, object?>
        {
            ["id"] = id,
            ["method"] = method,
        };
        if (parameters != null) payload["params"] = parameters;
        if (!string.IsNullOrEmpty(sessionId)) payload["sessionId"] = sessionId;

        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        await ws.SendAsync(bytes, WebSocketMessageType.Text, true, ct);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));

        while (!timeout.Token.IsCancellationRequested)
        {
            var text = await ReceiveTextMessageAsync(ws, timeout.Token);
            if (text == null) return null;
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("id", out var rid) && rid.ValueKind == JsonValueKind.Number && rid.GetInt32() == id)
            {
                if (doc.RootElement.TryGetProperty("result", out var res))
                    return res.Clone();
                return null;
            }
        }
        return null;
    }

    private static async Task<string?> ReceiveTextMessageAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buffer = new byte[16384];
        using var ms = new MemoryStream();
        while (true)
        {
            var result = await ws.ReceiveAsync(buffer, ct);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (result.Count > 0) ms.Write(buffer, 0, result.Count);
            if (result.EndOfMessage)
                return Encoding.UTF8.GetString(ms.ToArray());
        }
    }

    private static async Task<string?> TryResolveBrowserWsUrlAsync(int port, CancellationToken ct)
    {
        // 1. Endpoint HTTP /json/version
        try
        {
            using var handler = new HttpClientHandler { UseProxy = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(2) };
            var json = await http.GetStringAsync($"http://127.0.0.1:{port}/json/version", ct);
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("webSocketDebuggerUrl", out var u)
                && u.GetString() is { Length: > 0 } wsUrl)
                return wsUrl;
        }
        catch { }

        // 2. Repli : fichier DevToolsActivePort
        try
        {
            var file = Path.Combine(ProfileDir, "DevToolsActivePort");
            if (File.Exists(file))
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var sr = new StreamReader(fs);
                var pLine = (await sr.ReadLineAsync(ct))?.Trim();
                var pathLine = (await sr.ReadLineAsync(ct))?.Trim();
                if (int.TryParse(pLine, out var parsedPort) && !string.IsNullOrEmpty(pathLine))
                    return $"ws://127.0.0.1:{parsedPort}{pathLine}";
            }
        }
        catch { }

        return null;
    }

    // ---------- Utilitaires processus & réseau ----------

    private async Task StopInternalAsync()
    {
        try { _sessionCts?.Cancel(); } catch { }
        _sessionCts?.Dispose();
        _sessionCts = null;

        // Arrêt gracieux de Chromium en premier (SIGTERM) pour qu'il sauvegarde ses cookies SQLite sur /data/browser-profile
        GracefulStopBrowser(ref _browser);
        KillProcess(ref _vnc);
        KillProcess(ref _wm);
        KillProcess(ref _xvfb);

        _vncPort = 0;
        _cdpPort = 0;
        CleanStaleLocks();

        if (_monitorTask != null && _monitorTask.Id != Task.CurrentId)
        {
            try { await Task.WhenAny(_monitorTask, Task.Delay(1500)); } catch { }
        }
        _monitorTask = null;
    }

    private static void GracefulStopBrowser(ref Process? proc)
    {
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
            {
                // Envoie SIGTERM sous Linux pour permettre à Chromium de flusher Cookies & Local Storage
                if (!OperatingSystem.IsWindows())
                {
                    try
                    {
                        using var term = Process.Start(new ProcessStartInfo("/bin/kill", $"-TERM {proc.Id}")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true,
                        });
                        term?.WaitForExit(1000);
                    }
                    catch { }
                }
                if (!proc.WaitForExit(4500))
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(2000);
                }
            }
        }
        catch { }
        finally
        {
            try { proc.Dispose(); } catch { }
            proc = null;
        }
    }

    private static void KillProcess(ref Process? proc)
    {
        if (proc == null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(2000);
            }
        }
        catch { }
        finally
        {
            try { proc.Dispose(); } catch { }
            proc = null;
        }
    }

    private static void CleanStaleLocks()
    {
        foreach (var path in new[]
        {
            "/tmp/.X99-lock",
            "/tmp/.X11-unix/X99",
            Path.Combine(ProfileDir, "DevToolsActivePort"),
            Path.Combine(ProfileDir, "SingletonLock"),
            Path.Combine(ProfileDir, "SingletonSocket"),
            Path.Combine(ProfileDir, "SingletonCookie"),
        })
        {
            try { File.Delete(path); } catch { }
        }
    }

    private static Process StartChild(string fileName, string arguments, Dictionary<string, string>? extraEnv)
    {
        var psi = new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (extraEnv != null)
            foreach (var kv in extraEnv) psi.Environment[kv.Key] = kv.Value;

        var p = Process.Start(psi) ?? throw new InvalidOperationException($"Impossible de lancer {fileName}");
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, _) => { };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    private static Process StartChild(string fileName, IEnumerable<string> args, Dictionary<string, string>? extraEnv)
    {
        var psi = new ProcessStartInfo(fileName)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (extraEnv != null)
            foreach (var kv in extraEnv) psi.Environment[kv.Key] = kv.Value;

        var p = Process.Start(psi) ?? throw new InvalidOperationException($"Impossible de lancer {fileName}");
        p.OutputDataReceived += (_, _) => { };
        p.ErrorDataReceived += (_, _) => { };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return p;
    }

    private static int PickFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<bool> WaitForFileAsync(string path, TimeSpan timeout, CancellationToken ct)
    {
        var end = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < end && !ct.IsCancellationRequested)
        {
            if (Path.Exists(path)) return true;
            await Task.Delay(100, ct);
        }
        return Path.Exists(path);
    }

    private static async Task<bool> WaitForTcpPortAsync(int port, TimeSpan timeout, CancellationToken ct)
    {
        var end = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < end && !ct.IsCancellationRequested)
        {
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(IPAddress.Loopback, port, ct);
                return true;
            }
            catch { await Task.Delay(120, ct); }
        }
        return false;
    }

    private static string? FindChromiumExecutable() =>
        FindExecutable("chromium")
        ?? FindExecutable("chromium-browser")
        ?? FindExecutable("google-chrome")
        ?? FindExecutable("google-chrome-stable");

    private static string? FindExecutable(string name)
    {
        foreach (var dir in new[] { "/usr/bin", "/usr/local/bin", "/bin" })
        {
            var full = Path.Combine(dir, name);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        _lifecycleLock.Dispose();
    }
}
