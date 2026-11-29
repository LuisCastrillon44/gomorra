namespace Application.Ventas;

/// <summary>Consultas de ventas para reportes (solo lectura).</summary>
public interface IVentasRepository
{
    /// <param name="anterior">Periodo con el que se compara (opcional).</param>
    Task<ResumenVentasDto> ResumenAsync(PeriodoVentas periodo, PeriodoVentas? anterior, CancellationToken cancellationToken);

    /// <summary>Ventas (con su detalle) de la más reciente a la más antigua.</summary>
    Task<PaginaVentasDto> HistorialAsync(FiltroHistorialVentas filtro, CancellationToken cancellationToken);
}
