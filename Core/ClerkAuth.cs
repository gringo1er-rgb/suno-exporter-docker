using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace SunoExporter;

/**
 * Auth Clerk permanente pour suno.com :
 * - Le cookie __client (sur auth.suno.com, valide ~365 jours) est persisté dans settings.json
 *   et permet de renouveler silencieusement le JWT __session (valide 1h) avant expiration,
 *   tout en enregistrant les rotations Set-Cookie renvoyées par Clerk.
 * - Repli transparent sur le cookie __session seul si l'utilisateur l'a collé manuellement.
 */
public static class ClerkAuth
{
    private const string ClerkJsVersion = "5.35.0";
    private static readonly HttpClient Http = new(new HttpClientHandler
    {
        UseCookies = false,
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
    })
    {
        Timeout = TimeSpan.FromSeconds(25),
    };

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static string? _cachedJwt;
    private static long _cachedExp;

    public record JwtClaims(string? Sid, long Exp, string? Handle, string? Email);

    public static (string? Token, string? Error) ParseSessionInput(string? input, long now)
    {
        var text = input?.Trim() ?? "";
        if (text.StartsWith("__session=", StringComparison.Ordinal))
            text = text["__session=".Length..].Trim();
        text = text.TrimEnd(';').TrimEnd();
        if (text.Length == 0) return (null, "Colle la valeur de la session Suno pour continuer.");
        var parts = text.Split('.');
        if (parts.Length != 3 || parts.Any(p => p.Length == 0 || p.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_'))
            || DecodeJwt(text) is not { Exp: > 0 } claims)
            return (null, "Cette valeur n’est pas une session Suno complète. Consulte l’aide ci-dessus.");
        if (claims.Exp <= now) return (null, "La session a expiré. Actualise Suno dans le navigateur, puis importe la nouvelle valeur.");
        return (text, null);
    }

    public static JwtClaims? DecodeJwt(string token)
    {
        try
        {
            var parts = token.Split('.');
            if (parts.Length < 2) return null;
            var payload = Base64UrlDecode(parts[1]);
            using var doc = JsonDocument.Parse(payload);
            var root = doc.RootElement;
            var sid = root.TryGetProperty("sid", out var s) ? s.GetString() : null;
            var exp = root.TryGetProperty("exp", out var e) && e.TryGetInt64(out var l) ? l : 0L;
            var handle = root.TryGetProperty("suno/handle", out var h) ? h.GetString() : null;
            var email = root.TryGetProperty("suno.com/claims/email", out var em) ? em.GetString() : null;
            return new JwtClaims(sid, exp, handle, email);
        }
        catch { return null; }
    }

    public static string FormatAccountLabel(JwtClaims? claims)
    {
        if (claims == null) return "";
        if (!string.IsNullOrWhiteSpace(claims.Handle) && !string.IsNullOrWhiteSpace(claims.Email))
            return $"@{claims.Handle} ({claims.Email})";
        if (!string.IsNullOrWhiteSpace(claims.Handle)) return $"@{claims.Handle}";
        if (!string.IsNullOrWhiteSpace(claims.Email)) return claims.Email;
        return "";
    }

    private static byte[] Base64UrlDecode(string s)
    {
        var t = s.Replace('-', '+').Replace('_', '/');
        switch (t.Length % 4) { case 2: t += "=="; break; case 3: t += "="; break; }
        return Convert.FromBase64String(t);
    }

    public static void Invalidate()
    {
        _cachedJwt = null;
        _cachedExp = 0;
    }

    public static string? SessionCookie =>
        string.IsNullOrWhiteSpace(Settings.Current.SessionCookie) ? null : Settings.Current.SessionCookie.Trim();

    public static bool HasPersistentClient => Settings.Current.HasPersistentClient;

    public static bool IsConnected
    {
        get
        {
            if (HasPersistentClient) return true;
            var session = SessionCookie;
            if (session == null) return false;
            var claims = DecodeJwt(session);
            return claims is { Exp: > 0 } && claims.Exp > DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        }
    }

    /** JWT d'accès frais (renouvelé silencieusement via __client si expiré ou proche d'expiration). */
    public static async Task<string?> AccessTokenAsync(CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            // 1. Cache mémoire encore valide avec marge de 2 minutes
            if (!string.IsNullOrEmpty(_cachedJwt) && _cachedExp > now + 120)
                return _cachedJwt;

            // 2. SessionCookie en cours encore valide avec marge de 2 minutes
            var session = SessionCookie;
            if (session != null)
            {
                var claims = DecodeJwt(session);
                if (claims is { Exp: > 0 } && claims.Exp > now + 120)
                {
                    _cachedJwt = session;
                    _cachedExp = claims.Exp;
                    return session;
                }
            }

            // 3. Renouvellement silencieux via le cookie persistant __client (auth.suno.com)
            if (HasPersistentClient)
            {
                var fresh = await RefreshFromPersistentClientCoreAsync(cancellationToken);
                if (fresh != null)
                    return fresh;
            }

            // 4. Repli : si le JWT courant n'est pas encore expiré (dans les 2 dernières minutes)
            if (session != null)
            {
                var claims = DecodeJwt(session);
                if (claims is { Exp: > 0 } && claims.Exp > now + 5)
                {
                    _cachedJwt = session;
                    _cachedExp = claims.Exp;
                    return session;
                }
                // Dernier recours : tentative d'échange legacy
                var exchanged = await ExchangeSessionAsync(session, cancellationToken);
                if (exchanged != null)
                {
                    _cachedJwt = exchanged;
                    _cachedExp = DecodeJwt(exchanged)?.Exp ?? (now + 50);
                    return exchanged;
                }
            }

            return null;
        }
        finally { Gate.Release(); }
    }

    /** Force un renouvellement immédiat via le cookie persistant __client (keep-alive & bouton manuel). */
    public static async Task<(bool Ok, string Message)> ForceRefreshAsync(CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken);
        try
        {
            if (!HasPersistentClient)
                return (false, "Aucun cookie persistant __client enregistré. Reconnectez-vous via le navigateur intégré pour activer la permanence.");

            var fresh = await RefreshFromPersistentClientCoreAsync(cancellationToken);
            if (fresh == null)
                return (false, "Clerk n'a pas renouvelé la session. Reconnectez-vous via le navigateur intégré.");

            var claims = DecodeJwt(fresh);
            var remMin = claims is { Exp: > 0 }
                ? Math.Max(0, (claims.Exp - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) / 60)
                : 60;
            return (true, $"Session renouvelée automatiquement (jeton valide {remMin} min).");
        }
        finally { Gate.Release(); }
    }

    private static async Task<string?> RefreshFromPersistentClientCoreAsync(CancellationToken ct)
    {
        var s = Settings.Current;
        var hosts = new List<string>();
        if (!string.IsNullOrWhiteSpace(s.ClerkHost)) hosts.Add(s.ClerkHost.Trim().TrimStart('.'));
        if (!hosts.Contains("auth.suno.com", StringComparer.OrdinalIgnoreCase)) hosts.Add("auth.suno.com");
        if (!hosts.Contains("clerk.suno.com", StringComparer.OrdinalIgnoreCase)) hosts.Add("clerk.suno.com");

        var currentSid = !string.IsNullOrWhiteSpace(s.ClerkSessionId)
            ? s.ClerkSessionId.Trim()
            : (SessionCookie != null ? DecodeJwt(SessionCookie)?.Sid : null);

        foreach (var host in hosts)
        {
            // A. Tentative directe POST /v1/client/sessions/{sid}/tokens
            if (!string.IsNullOrEmpty(currentSid))
            {
                var jwt = await TryMintSessionTokenAsync(host, currentSid, ct);
                if (jwt != null)
                {
                    PersistFreshJwt(jwt, host, currentSid);
                    return jwt;
                }
            }

            // B. Découverte/synchronisation via GET /v1/client (récupère le sid actif + rotation __client)
            var (activeSid, inlineJwt) = await TryFetchClientStateAsync(host, ct);
            if (!string.IsNullOrEmpty(activeSid))
            {
                // On demande un jeton neuf de 1h pour être sûr d'avoir la durée maximale
                var minted = await TryMintSessionTokenAsync(host, activeSid, ct) ?? inlineJwt;
                if (!string.IsNullOrEmpty(minted))
                {
                    PersistFreshJwt(minted, host, activeSid);
                    return minted;
                }
            }
        }

        return null;
    }

    private static void PersistFreshJwt(string jwt, string host, string? sid)
    {
        var s = Settings.Current;
        var claims = DecodeJwt(jwt);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        s.SessionCookie = jwt;
        s.ClerkHost = host;
        if (!string.IsNullOrEmpty(claims?.Sid ?? sid))
            s.ClerkSessionId = claims?.Sid ?? sid!;
        var label = FormatAccountLabel(claims);
        if (!string.IsNullOrEmpty(label))
            s.AccountLabel = label;
        s.LastRefreshAt = DateTimeOffset.UtcNow.ToString("O");
        s.Save();

        _cachedJwt = jwt;
        _cachedExp = claims?.Exp ?? (now + 3500);
    }

    private static string BuildClerkCookieHeader()
    {
        var cookies = Settings.Current.ClerkCookies;
        if (cookies == null || cookies.Count == 0) return "";
        return string.Join("; ", cookies
            .Where(kv => !string.IsNullOrWhiteSpace(kv.Key) && !string.IsNullOrWhiteSpace(kv.Value))
            .Select(kv => $"{kv.Key}={kv.Value}"));
    }

    private static void ApplySetCookies(HttpResponseMessage resp)
    {
        if (!resp.Headers.TryGetValues("Set-Cookie", out var setCookies)) return;
        var s = Settings.Current;
        var changed = false;

        foreach (var raw in setCookies)
        {
            var parts = raw.Split(';');
            if (parts.Length == 0) continue;
            var eq = parts[0].IndexOf('=');
            if (eq <= 0) continue;
            var name = parts[0][..eq].Trim();
            var value = parts[0][(eq + 1)..].Trim();

            var isClerkCookie =
                (name.StartsWith("__client", StringComparison.Ordinal) && !name.StartsWith("__client_uat", StringComparison.Ordinal))
                || name.Equals("sessionid", StringComparison.OrdinalIgnoreCase);
            if (!isClerkCookie || string.IsNullOrEmpty(value)) continue;

            if (!s.ClerkCookies.TryGetValue(name, out var existing) || existing != value)
            {
                s.ClerkCookies[name] = value;
                changed = true;
            }

            // Met à jour la date d'expiration estimée du cookie __client
            if (name.StartsWith("__client", StringComparison.Ordinal))
            {
                foreach (var attr in parts.Skip(1))
                {
                    var trimmed = attr.Trim();
                    if (trimmed.StartsWith("Max-Age=", StringComparison.OrdinalIgnoreCase)
                        && long.TryParse(trimmed["Max-Age=".Length..].Trim(), out var maxAge) && maxAge > 0)
                    {
                        s.ClerkExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + maxAge;
                        changed = true;
                    }
                    else if (trimmed.StartsWith("Expires=", StringComparison.OrdinalIgnoreCase)
                        && DateTimeOffset.TryParse(trimmed["Expires=".Length..].Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expDt))
                    {
                        var unix = expDt.ToUnixTimeSeconds();
                        if (unix > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                        {
                            s.ClerkExpiresAt = unix;
                            changed = true;
                        }
                    }
                }
            }
        }

        if (changed)
        {
            try { s.Save(); } catch { }
        }
    }

    private static async Task<string?> TryMintSessionTokenAsync(string host, string sid, CancellationToken ct)
    {
        var cookieHeader = BuildClerkCookieHeader();
        if (string.IsNullOrEmpty(cookieHeader)) return null;

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post,
                $"https://{host}/v1/client/sessions/{Uri.EscapeDataString(sid)}/tokens?_clerk_js_version={ClerkJsVersion}");
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("Origin", "https://suno.com");
            req.Headers.Referrer = new Uri("https://suno.com/");
            req.Headers.UserAgent.ParseAdd(SunoApi.Ua);
            req.Content = new ByteArrayContent(Array.Empty<byte>());

            using var resp = await Http.SendAsync(req, ct);
            ApplySetCookies(resp);
            if (!resp.IsSuccessStatusCode) return null;

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.TryGetProperty("jwt", out var j) && j.GetString() is { Length: > 20 } jwt)
                return jwt;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        return null;
    }

    private static async Task<(string? ActiveSid, string? InlineJwt)> TryFetchClientStateAsync(string host, CancellationToken ct)
    {
        var cookieHeader = BuildClerkCookieHeader();
        if (string.IsNullOrEmpty(cookieHeader)) return (null, null);

        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,
                $"https://{host}/v1/client?_clerk_js_version={ClerkJsVersion}");
            req.Headers.TryAddWithoutValidation("Cookie", cookieHeader);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            req.Headers.TryAddWithoutValidation("Origin", "https://suno.com");
            req.Headers.Referrer = new Uri("https://suno.com/");
            req.Headers.UserAgent.ParseAdd(SunoApi.Ua);

            using var resp = await Http.SendAsync(req, ct);
            ApplySetCookies(resp);
            if (!resp.IsSuccessStatusCode) return (null, null);

            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            var root = doc.RootElement.TryGetProperty("response", out var r) && r.ValueKind == JsonValueKind.Object
                ? r
                : doc.RootElement;

            var lastSid = root.TryGetProperty("last_active_session_id", out var ls) ? ls.GetString() : null;
            string? pickedSid = lastSid;
            string? inlineJwt = null;

            if (root.TryGetProperty("sessions", out var sessions) && sessions.ValueKind == JsonValueKind.Array)
            {
                foreach (var sess in sessions.EnumerateArray())
                {
                    var id = sess.TryGetProperty("id", out var sidEl) ? sidEl.GetString() : null;
                    var status = sess.TryGetProperty("status", out var stEl) ? stEl.GetString() : null;
                    if (string.IsNullOrEmpty(id)) continue;
                    var isMatch = (!string.IsNullOrEmpty(lastSid) && id == lastSid) || status == "active";
                    if (isMatch || pickedSid == null)
                    {
                        pickedSid = id;
                        if (sess.TryGetProperty("last_active_token", out var lat)
                            && lat.ValueKind == JsonValueKind.Object
                            && lat.TryGetProperty("jwt", out var jwtEl)
                            && jwtEl.GetString() is { Length: > 20 } tok)
                            inlineJwt = tok;
                        if (isMatch) break;
                    }
                }
            }

            return (pickedSid, inlineJwt);
        }
        catch (Exception) when (!ct.IsCancellationRequested) { }
        return (null, null);
    }

    /** Teste une session candidate sans modifier la session active ni les réglages. */
    internal static async Task<string?> ExchangeSessionAsync(string session, CancellationToken cancellationToken = default)
    {
        var claims = DecodeJwt(session);
        if (!string.IsNullOrEmpty(claims?.Sid))
        {
            foreach (var host in new[] { "auth.suno.com", "clerk.suno.com" })
            {
                try
                {
                    using var req = new HttpRequestMessage(HttpMethod.Post,
                        $"https://{host}/v1/client/sessions/{Uri.EscapeDataString(claims.Sid)}/tokens?_clerk_js_version={ClerkJsVersion}");
                    req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + session);
                    req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                    req.Headers.TryAddWithoutValidation("Origin", "https://suno.com");
                    req.Headers.Referrer = new Uri("https://suno.com/");
                    req.Headers.UserAgent.ParseAdd(SunoApi.Ua);
                    req.Content = new ByteArrayContent(Array.Empty<byte>());
                    using var resp = await Http.SendAsync(req, cancellationToken);
                    if (resp.IsSuccessStatusCode)
                    {
                        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cancellationToken));
                        if (doc.RootElement.TryGetProperty("jwt", out var j) && j.GetString() is { Length: > 10 } jwt)
                            return jwt;
                    }
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested) { }
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        return claims is { Exp: > 0 } && claims.Exp <= DateTimeOffset.UtcNow.ToUnixTimeSeconds() ? null : session;
    }
}
