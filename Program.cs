using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using SunoExporter;
using SunoExporter.Mcp;
using SunoExporter.Services;

var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = Directory.Exists(webRoot) ? webRoot : "wwwroot",
});

var port = Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } p && int.TryParse(p, out var parsed)
    ? parsed
    : 8688;
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.AddSingleton<ExportJobService>();
builder.Services.AddSingleton<BrowserLoginService>();
builder.Services.AddSingleton<McpHandler>();
builder.Services.AddHostedService<SessionKeepAliveService>();
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
});

var app = builder.Build();

// Initialise les réglages dès le démarrage (génère le token MCP et crée /data & /exports).
var initialSettings = Settings.Current;
Directory.CreateDirectory(Settings.DataDir);
Directory.CreateDirectory(initialSettings.ExportFolder);

app.UseWebSockets(new WebSocketOptions
{
    KeepAliveInterval = TimeSpan.FromSeconds(25),
});
app.UseDefaultFiles();
app.UseStaticFiles();

if (Directory.Exists("/usr/share/novnc"))
{
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new PhysicalFileProvider("/usr/share/novnc"),
        RequestPath = "/novnc",
    });
}

var browserLogin = app.Services.GetRequiredService<BrowserLoginService>();
app.Lifetime.ApplicationStopping.Register(() =>
{
    try { browserLogin.StopAsync().GetAwaiter().GetResult(); } catch { }
});

// Healthcheck Docker
app.MapGet("/api/health", () => Results.Ok(new
{
    status = "ok",
    version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.0.0",
    exportDir = Settings.Current.ExportFolder,
}));

// ---------- MCP Endpoint (Streamable HTTP) ----------
app.MapMethods("/mcp", new[] { "POST", "GET", "DELETE" }, async (HttpContext ctx, McpHandler mcp) =>
{
    await mcp.HandleAsync(ctx);
});

// ---------- REST API (Interface Web d'administration & utilisation) ----------

app.MapGet("/api/status", (ExportJobService jobs) =>
{
    var s = Settings.Current;
    var session = ClerkAuth.SessionCookie;
    var claims = session != null ? ClerkAuth.DecodeJwt(session) : null;
    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    var persistent = ClerkAuth.HasPersistentClient;
    var tokenRemainingMinutes = claims is { Exp: > 0 } ? Math.Max(0, (claims.Exp - now) / 60) : (long?)null;
    var remainingDays = persistent && s.ClerkExpiresAt > now
        ? Math.Max(0, (s.ClerkExpiresAt - now) / 86400)
        : (claims is { Exp: > 0 } ? Math.Max(0, (claims.Exp - now) / 86400) : (long?)null);
    var sessionExpired = claims is { Exp: > 0 } && claims.Exp <= now;
    var connected = persistent || (session != null && !sessionExpired);
    var expired = !persistent && sessionExpired;
    var files = jobs.ListFiles();

    return Results.Ok(new
    {
        version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.2.0",
        connected,
        persistentAuth = persistent,
        expired,
        accountLabel = s.AccountLabel,
        remainingDays,
        tokenRemainingMinutes,
        lastRefreshAt = s.LastRefreshAt,
        exportFolder = s.ExportFolder,
        defaultSubdir = s.DefaultSubdir,
        namePattern = s.NamePattern,
        deleteSourcesAfterConvert = s.DeleteSourcesAfterConvert,
        theme = s.Theme,
        fileCount = files.Count,
        mp3Count = files.Count(f => f.Extension == ".mp3"),
        convertibleCount = files.Count(f => f.Convertible),
        currentJob = jobs.CurrentJob,
        browserLoginAvailable = BrowserLoginService.IsAvailable,
    });
});

// ---------- Connexion interactive Suno (E-mail/Mot de passe & OAuth Google/Apple/Discord) ----------

app.MapGet("/api/login-browser/status", (BrowserLoginService browser) =>
    Results.Ok(browser.GetStatus()));

app.MapPost("/api/login-browser/start", async (BrowserStartRequest? req, BrowserLoginService browser, CancellationToken ct) =>
{
    var status = await browser.StartAsync(req?.ClearProfile == true, ct);
    return status.State == "error" ? Results.BadRequest(status) : Results.Ok(status);
});

app.MapPost("/api/login-browser/stop", async (BrowserLoginService browser) =>
{
    await browser.StopAsync();
    return Results.Ok(browser.GetStatus());
});

app.MapPost("/api/login-browser/clear-profile", async (BrowserLoginService browser) =>
{
    await browser.ClearProfileAsync();
    return Results.Ok(browser.GetStatus());
});

app.MapPost("/api/login-browser/signin", async (BrowserLoginService browser, CancellationToken ct) =>
{
    var ok = await browser.NavigateToSignInAsync(ct);
    return Results.Ok(new { ok });
});

app.MapGet("/api/login-browser/ws", async (HttpContext ctx, BrowserLoginService browser) =>
{
    await browser.ProxyVncWebSocketAsync(ctx);
});

app.MapPost("/api/session", async (SessionRequest req, ExportJobService jobs, CancellationToken ct) =>
{
    var (token, error) = ClerkAuth.ParseSessionInput(req.Cookie, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
    if (token == null) return Results.BadRequest(new { error });

    try
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(25));
        if (!await SunoApi.VerifySessionAsync(token, timeout.Token))
            return Results.BadRequest(new { error = "Suno n'a pas accepté cette session. Copiez un nouveau cookie __session." });

        var claims = ClerkAuth.DecodeJwt(token);
        var s = Settings.Current;
        s.SessionCookie = token;
        if (!string.IsNullOrEmpty(claims?.Sid)) s.ClerkSessionId = claims.Sid;
        var label = ClerkAuth.FormatAccountLabel(claims);
        if (!string.IsNullOrEmpty(label)) s.AccountLabel = label;
        s.LastRefreshAt = DateTimeOffset.UtcNow.ToString("O");
        s.Save();
        ClerkAuth.Invalidate();
        jobs.InvalidateLibraryCache();
        return Results.Ok(new { ok = true, message = "Session Suno vérifiée et enregistrée." });
    }
    catch (Exception e)
    {
        return Results.BadRequest(new { error = $"Vérification impossible : {e.Message}" });
    }
});

app.MapPost("/api/session/refresh", async (CancellationToken ct) =>
{
    var (ok, message) = await ClerkAuth.ForceRefreshAsync(ct);
    return ok ? Results.Ok(new { ok = true, message }) : Results.BadRequest(new { ok = false, error = message });
});

app.MapDelete("/api/session", (ExportJobService jobs) =>
{
    Settings.Current.ClearAuth();
    Settings.Current.Save();
    ClerkAuth.Invalidate();
    jobs.InvalidateLibraryCache();
    return Results.Ok(new { ok = true });
});

app.MapPut("/api/settings", (SettingsUpdateRequest req, ExportJobService jobs) =>
{
    var s = Settings.Current;
    if (req.NamePattern is "title" or "title_artist" or "artist_title")
        s.NamePattern = req.NamePattern;
    if (req.DeleteSourcesAfterConvert.HasValue)
        s.DeleteSourcesAfterConvert = req.DeleteSourcesAfterConvert.Value;
    if (req.Theme is "dark" or "light")
        s.Theme = req.Theme;
    if (req.DefaultSubdir != null)
    {
        var clean = req.DefaultSubdir.Trim().Replace('\\', '/').Trim('/');
        if (clean.Length > 0) jobs.ResolveSafePath(clean); // valide l'absence de traversée
        s.DefaultSubdir = clean;
    }
    s.Save();
    return Results.Ok(new
    {
        s.NamePattern,
        s.DeleteSourcesAfterConvert,
        s.Theme,
        s.DefaultSubdir,
        s.ExportFolder,
    });
});

app.MapGet("/api/mcp/info", (HttpContext ctx) =>
{
    var host = ctx.Request.Host.HasValue ? ctx.Request.Host.Value : $"127.0.0.1:{port}";
    var scheme = ctx.Request.Scheme;
    var endpoint = $"{scheme}://{host}/mcp";
    var token = Settings.Current.EffectiveMcpToken;
    return Results.Ok(new
    {
        endpoint,
        token,
        tokenFromEnv = Settings.IsMcpTokenFromEnv,
        tools = McpHandler.ToolDefinitions,
    });
});

app.MapPost("/api/mcp/rotate-token", () =>
{
    if (Settings.IsMcpTokenFromEnv)
        return Results.BadRequest(new { error = "Le token MCP est défini via la variable d'environnement SUNO_MCP_TOKEN." });
    Settings.Current.McpToken = Settings.GenerateToken();
    Settings.Current.Save();
    return Results.Ok(new { token = Settings.Current.McpToken });
});

app.MapGet("/api/workspaces", async (bool? refresh, ExportJobService jobs) =>
{
    try
    {
        var ws = await jobs.GetWorkspacesAsync(refresh == true);
        return Results.Ok(ws);
    }
    catch (Exception e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapGet("/api/clips", async (string? workspaceId, string? query, int? limit, bool? refresh, ExportJobService jobs, CancellationToken ct) =>
{
    try
    {
        var clips = await jobs.SearchClipsAsync(workspaceId, query, limit ?? 200, refresh == true, ct);
        return Results.Ok(clips);
    }
    catch (Exception e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapGet("/api/clips/{id}", async (string id, ExportJobService jobs) =>
{
    try
    {
        var clip = await jobs.GetClipAsync(id);
        return clip == null ? Results.NotFound(new { error = "Piste introuvable" }) : Results.Ok(clip);
    }
    catch (Exception e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapGet("/api/preview/{clipId}", async (string clipId, ExportJobService jobs) =>
{
    try
    {
        var path = await jobs.GetOrDecryptPreviewAsync(clipId);
        return Results.File(path, "audio/mp4", enableRangeProcessing: true);
    }
    catch (Exception e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapGet("/api/files", (string? subdir, string? ext, ExportJobService jobs) =>
{
    try
    {
        return Results.Ok(new
        {
            exportFolder = Settings.Current.ExportFolder,
            subdir = subdir ?? "",
            subdirs = jobs.ListSubdirs(),
            files = jobs.ListFiles(subdir, ext),
        });
    }
    catch (Exception e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapGet("/api/files/stream", (string path, bool? download, ExportJobService jobs) =>
{
    try
    {
        var full = jobs.ResolveSafePath(path, allowEmpty: false);
        if (!File.Exists(full)) return Results.NotFound(new { error = "Fichier introuvable" });
        var ext = Path.GetExtension(full).ToLowerInvariant();
        var mime = ext switch
        {
            ".mp3" => "audio/mpeg",
            ".m4a" => "audio/mp4",
            ".wav" => "audio/wav",
            _ => "application/octet-stream",
        };
        return Results.File(full, mime, download == true ? Path.GetFileName(full) : null, enableRangeProcessing: true);
    }
    catch (Exception e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapGet("/api/files/text", async (string path, ExportJobService jobs) =>
{
    try
    {
        var full = jobs.ResolveSafePath(path, allowEmpty: false);
        if (!File.Exists(full)) return Results.NotFound(new { error = "Fichier introuvable" });
        var raw = await File.ReadAllTextAsync(full);
        SidecarMeta? meta = Path.GetExtension(full).Equals(".txt", StringComparison.OrdinalIgnoreCase)
            ? SidecarMeta.Parse(raw)
            : null;
        return Results.Ok(new { name = Path.GetFileName(full), raw, meta });
    }
    catch (Exception e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapDelete("/api/files", (string path, ExportJobService jobs) =>
{
    try
    {
        jobs.DeleteFile(path);
        return Results.Ok(new { ok = true });
    }
    catch (Exception e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapPost("/api/jobs/export", async (ExportRequest req, ExportJobService jobs, CancellationToken ct) =>
{
    if (req.ClipIds == null || req.ClipIds.Count == 0)
        return Results.BadRequest(new { error = "Aucune piste sélectionnée." });
    try
    {
        var job = await jobs.StartExportAsync(req.ClipIds, req.ConvertToMp3, req.Subdir, req.KeepSources, wait: false, ct);
        return Results.Accepted($"/api/jobs", job);
    }
    catch (Exception e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapPost("/api/jobs/convert", async (ConvertRequest req, ExportJobService jobs, CancellationToken ct) =>
{
    if (req.Paths == null || req.Paths.Count == 0)
        return Results.BadRequest(new { error = "Aucun fichier sélectionné." });
    try
    {
        var job = await jobs.StartConvertAsync(req.Paths, req.KeepSources, wait: false, ct);
        return Results.Accepted($"/api/jobs", job);
    }
    catch (Exception e) { return Results.BadRequest(new { error = e.Message }); }
});

app.MapPost("/api/jobs/cancel", (ExportJobService jobs) =>
{
    jobs.CancelCurrentJob();
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/jobs", (ExportJobService jobs) => Results.Ok(new
{
    current = jobs.CurrentJob,
    history = jobs.History,
}));

app.Run();

record SessionRequest(string? Cookie);
record BrowserStartRequest(bool ClearProfile = false);
record SettingsUpdateRequest(string? NamePattern, bool? DeleteSourcesAfterConvert, string? Theme, string? DefaultSubdir);
record ExportRequest(List<string>? ClipIds, bool ConvertToMp3 = true, string? Subdir = null, bool? KeepSources = null);
record ConvertRequest(List<string>? Paths, bool? KeepSources = null);
