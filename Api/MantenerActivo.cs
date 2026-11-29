namespace Api;

/// <summary>
/// Evita que Render (plan gratuito) duerma el servicio tras 15 minutos sin tráfico: cada 14 minutos hace
/// GET a su propia URL pública /health. Al pasar por Render cuenta como tráfico entrante, y el health check
/// también consulta la base de datos (así Supabase tampoco se pausa por inactividad).
/// </summary>
/// <remarks>
/// La URL sale de <c>MantenerActivo:Url</c> o, si no está, de <c>RENDER_EXTERNAL_URL</c> (Render la define sola).
/// Sin URL (por ejemplo, en local) el proceso no hace nada.
/// </remarks>
internal sealed class MantenerActivo(
    IHttpClientFactory httpClientFactory,
    IConfiguration configuracion,
    ILogger<MantenerActivo> logger) : BackgroundService
{
    private static readonly TimeSpan Intervalo = TimeSpan.FromMinutes(14);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var url = configuracion["MantenerActivo:Url"] ?? configuracion["RENDER_EXTERNAL_URL"];
        if (string.IsNullOrWhiteSpace(url))
        {
            logger.LogInformation("MantenerActivo desactivado: no hay URL pública (MantenerActivo:Url / RENDER_EXTERNAL_URL).");
            return;
        }

        var destino = new Uri(new Uri(url.TrimEnd('/') + "/"), "health");
        logger.LogInformation("MantenerActivo: se llamará a {Destino} cada {Minutos} minutos.", destino, Intervalo.TotalMinutes);

        using var temporizador = new PeriodicTimer(Intervalo);
        while (await temporizador.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var cliente = httpClientFactory.CreateClient(nameof(MantenerActivo));
                cliente.Timeout = TimeSpan.FromSeconds(30);
                using var respuesta = await cliente.GetAsync(destino, stoppingToken);
                if (!respuesta.IsSuccessStatusCode)
                {
                    logger.LogWarning("MantenerActivo: {Destino} respondió {Estado}.", destino, (int)respuesta.StatusCode);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                // Un fallo puntual no detiene el proceso: se reintenta en el siguiente ciclo.
                logger.LogWarning(ex, "MantenerActivo: no se pudo llamar a {Destino}.", destino);
            }
        }
    }
}
