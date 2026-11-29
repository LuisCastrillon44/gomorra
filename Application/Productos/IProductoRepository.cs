using Domain.Productos;

namespace Application.Productos;

public interface IProductoRepository
{
    Task<IReadOnlyList<ProductoDto>> ListarAsync(ProductoFiltro filtro, CancellationToken cancellationToken);
    Task<ProductoDto?> ObtenerAsync(long id, CancellationToken cancellationToken);

    /// <summary>Crea el producto con sus componentes en una sola transacción.</summary>
    Task<long> CrearAsync(Producto producto, IReadOnlyList<ComponenteRequest> componentes, CancellationToken cancellationToken);

    /// <summary>Actualiza el producto y reemplaza sus componentes en una sola transacción.</summary>
    Task<bool> ActualizarAsync(Producto producto, IReadOnlyList<ComponenteRequest> componentes, CancellationToken cancellationToken);

    Task<bool> DesactivarAsync(long id, CancellationToken cancellationToken);

    /// <summary>Productos (activos o no) de los ids dados, con si son compuestos.</summary>
    Task<IReadOnlyList<ProductoDto>> ObtenerVariosAsync(IReadOnlyCollection<long> ids, CancellationToken cancellationToken);

    /// <summary>Nombres de los productos que usan a <paramref name="id"/> como componente.</summary>
    Task<IReadOnlyList<string>> UsadoComoComponenteEnAsync(long id, CancellationToken cancellationToken);

    /// <summary>Stock actual del producto (0 si no tiene fila de inventario).</summary>
    Task<int> StockAsync(long id, CancellationToken cancellationToken);

    /// <summary>Si el producto está pedido en alguna cuenta abierta.</summary>
    Task<bool> EnCuentaAbiertaAsync(long id, CancellationToken cancellationToken);
}
