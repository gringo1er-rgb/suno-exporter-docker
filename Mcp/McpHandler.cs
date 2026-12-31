using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SunoExporter.Services;

namespace SunoExporter.Mcp;

/**
 * Serveur MCP (Model Context Protocol — Streamable HTTP JSON-RPC 2.0) sur /mcp.
 * Permet à Hermès (ou tout client MCP compatible) de lister les titres Suno,
 * lancer un export M4A+TXT ou un export+conversion MP3 taggé ID3v2.3 sur le
 * répertoire mappé du conteneur.
 */
public class McpHandler
{
    private readonly ExportJobService _jobs;
    private static readonly JsonSerializerOptions JsonOut = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
    };

    public McpHandler(ExportJobService jobs) => _jobs = jobs;

    public static readonly IReadOnlyList<object> ToolDefinitions = new object[]
    {
        new
        {
            name = "suno_status",
            description = "Vérifie l'état de Suno Exporter : validité de la session Suno, répertoire d'export mappé, nombre de fichiers et tâche en cours.",
            inputSchema = new { type = "object", properties = new { }, required = Array.Empty<string>() }
        },
        new
        {
            name = "suno_list_workspaces",
            description = "Liste tous les espaces de travail (workspaces) du compte Suno connecté avec leur identifiant et nombre de titres.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    refresh = new { type = "boolean", description = "Forcer le rechargement depuis l'API Suno (défaut: false)." }
                },
                required = Array.Empty<string>()
            }
        },
        new
        {
            name = "suno_list_clips",
            description = "Liste ou recherche les pistes Suno (par titre, artiste, tags ou modèle) dans un espace donné ou tous les espaces.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    workspace_id = new { type = "string", description = "ID d'un espace de travail Suno (optionnel ; vide = tous les espaces)." },
                    query = new { type = "string", description = "Filtre de recherche sur titre, artiste, tags, modèle ou ID (optionnel)." },
                    limit = new { type = "integer", description = "Nombre maximal de résultats (1 à 200, défaut: 50)." },
                    refresh = new { type = "boolean", description = "Forcer le rechargement depuis Suno (défaut: false)." }
                },
                required = Array.Empty<string>()
            }
        },
        new
        {
            name = "suno_get_clip",
            description = "Récupère la fiche complète d'une piste Suno par son identifiant (paroles, prompt, tags, modèle, durée, URL pochette).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    clip_id = new { type = "string", description = "Identifiant UUID de la piste Suno." }
                },
                required = new[] { "clip_id" }
            }
        },
        new
        {
            name = "suno_export_to_mp3",
            description = "Exporte un ou plusieurs titres Suno (déchiffrement Mango + paroles synchronisées + pochette) et les convertit directement en fichiers MP3 taggés ID3v2.3 sauvegardés dans le répertoire mappé.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    clip_ids = new
                    {
                        type = "array",
                        items = new { type = "string" },
                        description = "Liste d'identifiants de pistes Suno à exporter en MP3."
                    },
                    query = new { type = "string", description = "Alternative à clip_ids : recherche et exporte les pistes correspondant à ce titre/mot-clé." },
                    workspace_id = new { type = "string", description = "Restreindre la recherche query à un espace précis (optionnel)." },
                    max_tracks = new { type = "integer", description = "Nombre max de pistes quand query est utilisé (défaut: 5, max: 50)." },
                    subdir = new { type = "string", description = "Sous-dossier relatif dans le répertoire d'export (optionnel, ex: 'Actual')." },
                    keep_sources = new { type = "boolean", description = "Conserver les fichiers .m4a/.txt après conversion (défaut: selon réglage)." },
                    wait = new { type = "boolean", description = "Attendre la fin de l'export/conversion avant de répondre (défaut: true)." }
                },
                required = Array.Empty<string>()
            }
        },
        new
        {
            name = "suno_export_m4a",
            description = "Exporte un ou plusieurs titres Suno en M4A + sidecar TXT (sans conversion MP3).",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    clip_ids = new { type = "array", items = new { type = "string" }, description = "Identifiants des pistes Suno." },
                    subdir = new { type = "string", description = "Sous-dossier relatif dans le répertoire d'export (optionnel)." },
                    wait = new { type = "boolean", description = "Attendre la fin de l'export (défaut: true)." }
                },
                required = new[] { "clip_ids" }
            }
        },
        new
        {
            name = "suno_convert_to_mp3",
            description = "Convertit des fichiers .m4a ou .wav déjà présents dans le répertoire d'export en MP3 taggés ID3v2.3.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    paths = new { type = "array", items = new { type = "string" }, description = "Chemins relatifs des fichiers .m4a/.wav à convertir (vide = tous les fichiers convertibles du dossier)." },
                    subdir = new { type = "string", description = "Sous-dossier si paths est omis (optionnel)." },
                    keep_sources = new { type = "boolean", description = "Conserver les sources après conversion (optionnel)." },
                    wait = new { type = "boolean", description = "Attendre la fin de la conversion (défaut: true)." }
                },
                required = Array.Empty<string>()
            }
        },
        new
        {
            name = "suno_list_files",
            description = "Liste les fichiers exportés (.mp3, .m4a, .wav, .txt, .lrc) présents dans le répertoire d'export ou un sous-dossier.",
            inputSchema = new
            {
                type = "object",
                properties = new
                {
                    subdir = new { type = "string", description = "Sous-dossier relatif à lister (optionnel)." },
                    extension = new { type = "string", description = "Filtrer par extension : mp3, m4a, wav, txt, lrc (optionnel)." }
                },
                required = Array.Empty<string>()
            }
        },
        new
        {
            name = "suno_get_job",
            description = "Retourne l'état d'avancement de la tâche en cours et les dernières tâches terminées (fichiers générés, erreurs).",
            inputSchema = new { type = "object", properties = new { }, required = Array.Empty<string>() }
        },
    };

    private static bool IsAuthorized(HttpContext ctx)
    {
        var expected = Settings.Current.EffectiveMcpToken;
        if (string.IsNullOrWhiteSpace(expected)) return true;

        var auth = ctx.Request.Headers.Authorization.ToString();
        if (auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            var token = auth[7..].Trim();
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(token),
                Encoding.UTF8.GetBytes(expected));
        }
        var headerKey = ctx.Request.Headers["X-API-Key"].ToString().Trim();
        if (headerKey.Length > 0)
        {
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(headerKey),
                Encoding.UTF8.GetBytes(expected));
        }
        return false;
    }

    public async Task HandleAsync(HttpContext ctx)
    {
        if (!IsAuthorized(ctx))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            ctx.Response.Headers.WWWAuthenticate = "Bearer realm=\"suno-exporter-mcp\"";
            await ctx.Response.WriteAsJsonAsync(new { error = "Jeton MCP manquant ou invalide (Authorization: Bearer <token>)." });
            return;
        }

        if (HttpMethods.IsDelete(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        if (HttpMethods.IsGet(ctx.Request.Method))
        {
            // Streamable HTTP GET endpoint (heartbeat / server info).
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            ctx.Response.Headers.Allow = "POST, DELETE";
            return;
        }

        if (!HttpMethods.IsPost(ctx.Request.Method))
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        string rawBody;
        using (var reader = new StreamReader(ctx.Request.Body, Encoding.UTF8))
            rawBody = await reader.ReadToEndAsync(ctx.RequestAborted);

        if (string.IsNullOrWhiteSpace(rawBody))
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteRpcErrorAsync(ctx, null, -32700, "Corps JSON-RPC vide.");
            return;
        }

        JsonDocument doc;
        try { doc = JsonDocument.Parse(rawBody); }
        catch
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            await WriteRpcErrorAsync(ctx, null, -32700, "JSON invalide.");
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Array)
            {
                var responses = new JsonArray();
                foreach (var item in root.EnumerateArray())
                {
                    var resp = await DispatchOneAsync(item, ctx);
                    if (resp != null) responses.Add(resp);
                }
                if (responses.Count == 0)
                {
                    ctx.Response.StatusCode = StatusCodes.Status202Accepted;
                    return;
                }
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.WriteAsync(responses.ToJsonString(JsonOut), ctx.RequestAborted);
                return;
            }

            var single = await DispatchOneAsync(root, ctx);
            if (single == null)
            {
                ctx.Response.StatusCode = StatusCodes.Status202Accepted;
                return;
            }
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync(single.ToJsonString(JsonOut), ctx.RequestAborted);
        }
    }

    private async Task<JsonObject?> DispatchOneAsync(JsonElement req, HttpContext ctx)
    {
        var hasId = req.TryGetProperty("id", out var idEl) && idEl.ValueKind != JsonValueKind.Undefined;
        JsonNode? idNode = hasId ? JsonNode.Parse(idEl.GetRawText()) : null;
        var method = req.TryGetProperty("method", out var mEl) && mEl.ValueKind == JsonValueKind.String
            ? mEl.GetString() ?? ""
            : "";

        // Notifications (sans id) : pas de réponse JSON-RPC.
        if (!hasId || method.StartsWith("notifications/", StringComparison.Ordinal))
            return null;

        req.TryGetProperty("params", out var @params);

        try
        {
            switch (method)
            {
                case "initialize":
                {
                    var clientProto = @params.ValueKind == JsonValueKind.Object &&
                                      @params.TryGetProperty("protocolVersion", out var pv) &&
                                      pv.ValueKind == JsonValueKind.String
                        ? pv.GetString() ?? "2025-03-26"
                        : "2025-03-26";
                    var sessionId = ctx.Request.Headers["Mcp-Session-Id"].FirstOrDefault()
                                    ?? Guid.NewGuid().ToString("N");
                    ctx.Response.Headers["Mcp-Session-Id"] = sessionId;
                    return RpcResult(idNode, new
                    {
                        protocolVersion = clientProto,
                        capabilities = new { tools = new { listChanged = false } },
                        serverInfo = new { name = "suno-exporter-mcp", version = typeof(Program).Assembly.GetName().Version?.ToString(3) ?? "1.2.0" },
                        instructions = "Serveur MCP Suno Exporter. Utilise suno_status pour vérifier la session, suno_list_clips pour trouver des pistes, et suno_export_to_mp3 pour exporter et convertir directement en MP3 taggé ID3v2.3 dans le répertoire mappé."
                    });
                }

                case "ping":
                    return RpcResult(idNode, new { });

                case "tools/list":
                    return RpcResult(idNode, new { tools = ToolDefinitions });

                case "tools/call":
                {
                    var toolName = @params.ValueKind == JsonValueKind.Object &&
                                   @params.TryGetProperty("name", out var nEl) &&
                                   nEl.ValueKind == JsonValueKind.String
                        ? nEl.GetString() ?? ""
                        : "";
                    JsonElement args = default;
                    if (@params.ValueKind == JsonValueKind.Object &&
                        @params.TryGetProperty("arguments", out var aEl) &&
                        aEl.ValueKind == JsonValueKind.Object)
                        args = aEl;

                    var (ok, payload) = await ExecuteToolAsync(toolName, args, ctx.RequestAborted);
                    var text = JsonSerializer.Serialize(payload, new JsonSerializerOptions
                    {
                        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                        WriteIndented = true,
                    });
                    return RpcResult(idNode, new
                    {
                        content = new[] { new { type = "text", text } },
                        isError = !ok,
                    });
                }

                default:
                    return RpcError(idNode, -32601, $"Méthode MCP inconnue : {method}");
            }
        }
        catch (Exception e)
        {
            return RpcError(idNode, -32603, e.Message);
        }
    }

    private async Task<(bool Ok, object Payload)> ExecuteToolAsync(string name, JsonElement args, CancellationToken ct)
    {
        try
        {
            switch (name)
            {
                case "suno_status":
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
                    var files = _jobs.ListFiles();
                    return (true, new
                    {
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
                        fileCount = files.Count,
                        mp3Count = files.Count(f => f.Extension == ".mp3"),
                        convertibleCount = files.Count(f => f.Convertible),
                        currentJob = _jobs.CurrentJob,
                    });
                }

                case "suno_list_workspaces":
                {
                    var refresh = GetBool(args, "refresh", false);
                    var ws = await _jobs.GetWorkspacesAsync(refresh);
                    return (true, new
                    {
                        count = ws.Count,
                        workspaces = ws.Select(w => new { id = w.Id, name = w.Name, clipCount = w.ClipCount }),
                    });
                }

                case "suno_list_clips":
                {
                    var wsId = GetStr(args, "workspace_id");
                    var query = GetStr(args, "query");
                    var limit = GetInt(args, "limit", 50);
                    var refresh = GetBool(args, "refresh", false);
                    var clips = await _jobs.SearchClipsAsync(wsId, query, Math.Clamp(limit, 1, 200), refresh, ct);
                    return (true, new
                    {
                        count = clips.Count,
                        clips = clips.Select(c => new
                        {
                            id = c.Id,
                            title = c.Title,
                            artist = c.Artist,
                            tags = c.Tags,
                            model = c.Model,
                            durationSeconds = Math.Round(c.Duration, 1),
                            createdAt = c.CreatedAt,
                            workspaceId = c.WorkspaceId,
                            hasLyrics = !string.IsNullOrWhiteSpace(c.Lyrics),
                        }),
                    });
                }

                case "suno_get_clip":
                {
                    var clipId = GetStr(args, "clip_id");
                    if (string.IsNullOrWhiteSpace(clipId))
                        return (false, new { error = "Le paramètre clip_id est requis." });
                    var clip = await _jobs.GetClipAsync(clipId);
                    if (clip == null)
                        return (false, new { error = $"Piste introuvable : {clipId}" });
                    return (true, new
                    {
                        id = clip.Id,
                        title = clip.Title,
                        artist = clip.Artist,
                        tags = clip.Tags,
                        model = clip.Model,
                        durationSeconds = Math.Round(clip.Duration, 1),
                        createdAt = clip.CreatedAt,
                        prompt = clip.Prompt,
                        lyrics = clip.Lyrics,
                        imageUrl = clip.ImageUrl,
                        workspaceId = clip.WorkspaceId,
                    });
                }

                case "suno_export_to_mp3":
                {
                    var ids = GetStringList(args, "clip_ids");
                    var query = GetStr(args, "query");
                    var wsId = GetStr(args, "workspace_id");
                    var maxTracks = Math.Clamp(GetInt(args, "max_tracks", 5), 1, 50);
                    var subdir = GetStr(args, "subdir");
                    var keepSources = GetNullableBool(args, "keep_sources");
                    var wait = GetBool(args, "wait", true);

                    if (ids.Count == 0 && !string.IsNullOrWhiteSpace(query))
                    {
                        var found = await _jobs.SearchClipsAsync(wsId, query, maxTracks, false, ct);
                        ids = found.Select(c => c.Id).ToList();
                        if (ids.Count == 0)
                            return (false, new { error = $"Aucune piste Suno trouvée pour « {query} »." });
                    }
                    if (ids.Count == 0)
                        return (false, new { error = "Indiquez clip_ids ou query." });

                    var job = await _jobs.StartExportAsync(ids, convertToMp3: true, subdir, keepSources, wait, ct);
                    return (job.Errors.Count == 0, new
                    {
                        job,
                        exportFolder = Settings.Current.ExportFolder,
                    });
                }

                case "suno_export_m4a":
                {
                    var ids = GetStringList(args, "clip_ids");
                    if (ids.Count == 0)
                        return (false, new { error = "Le paramètre clip_ids est requis." });
                    var subdir = GetStr(args, "subdir");
                    var wait = GetBool(args, "wait", true);
                    var job = await _jobs.StartExportAsync(ids, convertToMp3: false, subdir, keepSources: true, wait, ct);
                    return (job.Errors.Count == 0, new
                    {
                        job,
                        exportFolder = Settings.Current.ExportFolder,
                    });
                }

                case "suno_convert_to_mp3":
                {
                    var paths = GetStringList(args, "paths");
                    var subdir = GetStr(args, "subdir");
                    var keepSources = GetNullableBool(args, "keep_sources");
                    var wait = GetBool(args, "wait", true);

                    if (paths.Count == 0)
                    {
                        paths = _jobs.ListFiles(subdir).Where(f => f.Convertible).Select(f => f.RelativePath).ToList();
                        if (paths.Count == 0)
                            return (false, new { error = "Aucun fichier .m4a ou .wav à convertir dans ce dossier." });
                    }

                    var job = await _jobs.StartConvertAsync(paths, keepSources, wait, ct);
                    return (job.Errors.Count == 0, new
                    {
                        job,
                        exportFolder = Settings.Current.ExportFolder,
                    });
                }

                case "suno_list_files":
                {
                    var subdir = GetStr(args, "subdir");
                    var ext = GetStr(args, "extension");
                    var files = _jobs.ListFiles(subdir, ext);
                    return (true, new
                    {
                        exportFolder = Settings.Current.ExportFolder,
                        subdir = subdir ?? "",
                        subdirs = string.IsNullOrWhiteSpace(subdir) ? _jobs.ListSubdirs() : new List<string>(),
                        count = files.Count,
                        files,
                    });
                }

                case "suno_get_job":
                    return (true, new
                    {
                        current = _jobs.CurrentJob,
                        history = _jobs.History.Take(10),
                    });

                default:
                    return (false, new { error = $"Outil MCP inconnu : {name}" });
            }
        }
        catch (Exception e)
        {
            return (false, new { error = e.Message });
        }
    }

    private static string? GetStr(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool GetBool(JsonElement args, string key, bool fallback) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) &&
        v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : fallback;

    private static bool? GetNullableBool(JsonElement args, string key) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) &&
        v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    private static int GetInt(JsonElement args, string key, int fallback) =>
        args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var v) && v.TryGetInt32(out var i)
            ? i
            : fallback;

    private static List<string> GetStringList(JsonElement args, string key)
    {
        var list = new List<string>();
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    list.Add(item.GetString()!);
        }
        return list;
    }

    private static JsonObject RpcResult(JsonNode? id, object result) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["result"] = JsonSerializer.SerializeToNode(result, JsonOut),
    };

    private static JsonObject RpcError(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject
        {
            ["code"] = code,
            ["message"] = message,
        },
    };

    private static async Task WriteRpcErrorAsync(HttpContext ctx, JsonNode? id, int code, string message)
    {
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.WriteAsync(RpcError(id, code, message).ToJsonString(JsonOut), ctx.RequestAborted);
    }
}
