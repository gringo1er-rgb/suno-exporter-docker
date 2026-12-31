namespace SunoExporter.Services;

/**
 * Maintien en vie permanent de la session Suno en arrière-plan :
 * renouvelle proactivement le JWT __session (valide 1h) grâce au cookie __client (valide 365j)
 * toutes les 20 minutes pour que l'interface Web et Hermès (MCP) restent toujours connectés.
 */
public class SessionKeepAliveService : BackgroundService
{
    private readonly ILogger<SessionKeepAliveService> _logger;

    public SessionKeepAliveService(ILogger<SessionKeepAliveService> logger)
    {
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Petite pause au démarrage pour laisser Kestrel s'initialiser
        try { await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (ClerkAuth.HasPersistentClient)
                {
                    var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    var currentExp = ClerkAuth.SessionCookie is { } s ? ClerkAuth.DecodeJwt(s)?.Exp ?? 0 : 0;
                    // Renouvelle s'il reste moins de 30 minutes (ou déjà expiré)
                    if (currentExp <= now + 1800)
                    {
                        var (ok, msg) = await ClerkAuth.ForceRefreshAsync(stoppingToken);
                        if (ok)
                            _logger.LogInformation("Keep-alive Suno : {Message}", msg);
                        else
                            _logger.LogWarning("Keep-alive Suno échoué : {Message}", msg);
                    }
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogWarning("Erreur keep-alive Suno : {Message}", ex.Message);
            }

            try { await Task.Delay(TimeSpan.FromMinutes(20), stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
