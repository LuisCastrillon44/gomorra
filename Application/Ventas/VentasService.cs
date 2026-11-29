using Application.Caja;
using Application.Common;

namespace Application.Ventas;

public sealed class VentasService(IVentasRepository repositorio)
{
    public const int LimiteMaximo = 100;
    private const int DiasMaximos = 400;

    /// <summary>
    /// Resumen del periodo. Si llegan <paramref name="anteriorDesde"/> y <paramref name="anteriorHasta"/>, incluye
    /// los totales de ese periodo para comparar (el cliente decide cuál: días previos, turno anterior…).
    /// </summary>
    public Task<ResumenVentasDto> ResumenAsync(
        DateTimeOffset desde,
        DateTimeOffset hasta,
        DateTimeOffset? anteriorDesde,
        DateTimeOffset? anteriorHasta,
        CancellationToken cancellationToken)
    {
        if ((anteriorDesde is null) != (anteriorHasta is null))
        {
            throw new ValidacionException("Para comparar se necesitan las dos fechas del periodo anterior.");
        }

        var anterior = anteriorDesde is { } d && anteriorHasta is { } h ? Periodo(d, h) : null;
        return repositorio.ResumenAsync(Periodo(desde, hasta), anterior, cancellationToken);
    }

    public Task<PaginaVentasDto> HistorialAsync(
        DateTimeOffset desde,
        DateTimeOffset hasta,
        long? cajaId,
        string? metodo,
        int limite,
        int offset,
        CancellationToken cancellationToken)
    {
        metodo = string.IsNullOrWhiteSpace(metodo) ? null : metodo.Trim().ToLowerInvariant();
        if (metodo is not null and not (MetodosPago.Efectivo or MetodosPago.Transferencia or MetodosPago.Mixto))
        {
            throw new ValidacionException(MetodosPago.MensajePatron);
        }

        var filtro = new FiltroHistorialVentas(
            Periodo(desde, hasta), cajaId, metodo, Math.Clamp(limite, 1, LimiteMaximo), Math.Max(offset, 0));
        return repositorio.HistorialAsync(filtro, cancellationToken);
    }

    private static PeriodoVentas Periodo(DateTimeOffset desde, DateTimeOffset hasta)
    {
        if (desde >= hasta)
        {
            throw new ValidacionException("La fecha inicial debe ser anterior a la final.");
        }

        if ((hasta - desde).TotalDays > DiasMaximos)
        {
            throw new ValidacionException($"El periodo no puede superar {DiasMaximos} días.");
        }

        return new PeriodoVentas(desde.UtcDateTime, hasta.UtcDateTime);
    }
}
