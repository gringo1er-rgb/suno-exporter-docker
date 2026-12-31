using System.Security.Cryptography;
using System.Text.Json;

namespace SunoExporter;

/** Réglages persistés dans /data/settings.json (ou SUNO_DATA_DIR). */
public class Settings
{
    public string SessionCookie { get; set; } = "";
    public Dictionary<string, string> ClerkCookies { get; set; } = new(StringComparer.Ordinal);
    public string ClerkHost { get; set; } = "auth.suno.com";
    public string ClerkSessionId { get; set; } = "";
    public long ClerkExpiresAt { get; set; } = 0;
    public string AccountLabel { get; set; } = "";
    public string LastRefreshAt { get; set; } = "";
    public string DeviceId { get; set; } = Guid.NewGuid().ToString();
    public string ExportFolder { get; set; } = DefaultExportFolder();
    public string DefaultSubdir { get; set; } = "";
    public string NamePattern { get; set; } = "title_artist"; // title | title_artist | artist_title
    public bool DeleteSourcesAfterConvert { get; set; } = true;
    public string Theme { get; set; } = "dark"; // dark | light
    public string McpToken { get; set; } = "";

    private static readonly object Sync = new();
    private static Settings? _current;

    public static string DataDir =>
        Environment.GetEnvironmentVariable("SUNO_DATA_DIR") is { Length: > 0 } env
            ? env
            : Path.Combine(AppContext.BaseDirectory, "data");

    public static string DefaultExportFolder() =>
        Environment.GetEnvironmentVariable("SUNO_EXPORT_DIR") is { Length: > 0 } env
            ? env
            : Path.Combine(AppContext.BaseDirectory, "exports");

    private static string ConfigFile => Path.Combine(DataDir, "settings.json");

    public static string GenerateToken() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');

    /** Token MCP effectif : variable d'environnement SUNO_MCP_TOKEN prioritaire, sinon settings.json. */
    public string EffectiveMcpToken
    {
        get
        {
            var env = Environment.GetEnvironmentVariable("SUNO_MCP_TOKEN");
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
            return McpToken;
        }
    }

    public static bool IsMcpTokenFromEnv =>
        !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SUNO_MCP_TOKEN"));

    public bool HasPersistentClient
    {
        get
        {
            if (ClerkCookies == null || ClerkCookies.Count == 0) return false;
            var hasClient = ClerkCookies.Any(kv =>
                kv.Key.StartsWith("__client", StringComparison.Ordinal)
                && !kv.Key.StartsWith("__client_uat", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(kv.Value));
            if (!hasClient) return false;
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return ClerkExpiresAt == 0 || ClerkExpiresAt > now;
        }
    }

    public void ClearAuth()
    {
        SessionCookie = "";
        ClerkCookies = new(StringComparer.Ordinal);
        ClerkSessionId = "";
        ClerkExpiresAt = 0;
        AccountLabel = "";
        LastRefreshAt = "";
    }

    public static Settings Current
    {
        get
        {
            if (_current != null) return _current;
            lock (Sync)
            {
                if (_current != null) return _current;
                Settings loaded;
                try
                {
                    loaded = File.Exists(ConfigFile)
                        ? JsonSerializer.Deserialize<Settings>(File.ReadAllText(ConfigFile)) ?? new()
                        : new();
                }
                catch { loaded = new(); }

                var changed = false;
                if (loaded.ClerkCookies == null)
                {
                    loaded.ClerkCookies = new(StringComparer.Ordinal);
                    changed = true;
                }
                if (string.IsNullOrWhiteSpace(loaded.ClerkHost))
                {
                    loaded.ClerkHost = "auth.suno.com";
                    changed = true;
                }
                var envExport = Environment.GetEnvironmentVariable("SUNO_EXPORT_DIR");
                if (!string.IsNullOrWhiteSpace(envExport) && loaded.ExportFolder != envExport)
                {
                    loaded.ExportFolder = envExport;
                    changed = true;
                }
                if (string.IsNullOrWhiteSpace(loaded.ExportFolder))
                {
                    loaded.ExportFolder = DefaultExportFolder();
                    changed = true;
                }
                if (string.IsNullOrWhiteSpace(loaded.DeviceId))
                {
                    loaded.DeviceId = Guid.NewGuid().ToString();
                    changed = true;
                }
                if (string.IsNullOrWhiteSpace(loaded.McpToken))
                {
                    loaded.McpToken = GenerateToken();
                    changed = true;
                }
                _current = loaded;
                if (changed)
                {
                    try { _current.Save(); } catch { }
                }
                return _current;
            }
        }
    }

    public void Save()
    {
        lock (Sync)
        {
            Directory.CreateDirectory(DataDir);
            var staging = Path.Combine(DataDir, $".settings-{Guid.NewGuid():N}.tmp");
            var options = new FileStreamOptions
            {
                Access = FileAccess.Write,
                Mode = FileMode.CreateNew,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            try
            {
                using (var stream = new FileStream(staging, options))
                    JsonSerializer.Serialize(stream, this, new JsonSerializerOptions { WriteIndented = true });
                File.Move(staging, ConfigFile, overwrite: true);
            }
            finally { try { File.Delete(staging); } catch { } }
        }
    }
}
