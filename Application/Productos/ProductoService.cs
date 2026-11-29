using Application.Categorias;
using Application.Common;
using Domain.Productos;

namespace Application.Productos;

public sealed class ProductoService(IProductoRepository repositorio, ICategoriaRepository categorias)
{
    public Task<IReadOnlyList<ProductoDto>> ListarAsync(ProductoFiltro filtro, CancellationToken cancellationToken) =>
        repositorio.ListarAsync(filtro, cancellationToken);

    public async Task<ProductoDto> ObtenerAsync(long id, CancellationToken cancellationToken) =>
        await repositorio.ObtenerAsync(id, cancellationToken) ?? throw NoEncontrado(id);

    public async Task<ProductoDto> CrearAsync(GuardarProductoRequest request, CancellationToken cancellationToken)
    {
        await ValidarCategoriaAsync(request, cancellationToken);
        await ValidarComponentesAsync(null, request.Componentes, cancellationToken);

        var id = await repositorio.CrearAsync(AProducto(0, request), request.Componentes, cancellationToken);
        return await ObtenerAsync(id, cancellationToken);
    }

    public async Task<ProductoDto> ActualizarAsync(long id, GuardarProductoRequest request, CancellationToken cancellationToken)
    {
        var actual = await ObtenerAsync(id, cancellationToken);
        await ValidarCategoriaAsync(request, cancellationToken);
        await ValidarComponentesAsync(id, request.Componentes, cancellationToken);

        // Lo apartado en cuentas abiertas se calcula con la configuración actual: no se cambia mientras esté pedido.
        if (CambianComponentes(actual.Componentes, request.Componentes)
            && await repositorio.EnCuentaAbiertaAsync(id, cancellationToken))
        {
            throw new ConflictoException(
                $"{actual.Nombre} está en una cuenta abierta. Cóbrala o quítalo de ella antes de cambiar lo que descuenta.");
        }

        if (!await repositorio.ActualizarAsync(AProducto(id, request), request.Componentes, cancellationToken))
        {
            throw NoEncontrado(id);
        }

        return await ObtenerAsync(id, cancellationToken);
    }

    public async Task DesactivarAsync(long id, CancellationToken cancellationToken)
    {
        if (!await repositorio.DesactivarAsync(id, cancellationToken))
        {
            throw NoEncontrado(id);
        }
    }

    /// <summary>
    /// La categoría debe existir. Si el producto queda activo, la categoría también debe estar activa
    /// (así una categoría inactiva nunca tiene productos activos).
    /// </summary>
    private async Task ValidarCategoriaAsync(GuardarProductoRequest request, CancellationToken cancellationToken)
    {
        var categoria = await categorias.ObtenerAsync(request.CategoriaId, cancellationToken)
            ?? throw new ValidacionException($"No existe la categoría {request.CategoriaId}.");

        if (request.Activo && !categoria.Activo)
        {
            throw new ValidacionException($"La categoría \"{categoria.Nombre}\" está inactiva.");
        }
    }

    /// <summary>
    /// Reglas de los productos compuestos: un solo nivel (un componente no puede ser compuesto y un producto
    /// que es componente de otro no puede volverse compuesto), sin repetidos, sin incluirse a sí mismo,
    /// componentes existentes y activos, y el compuesto sin stock propio.
    /// </summary>
    private async Task ValidarComponentesAsync(
        long? id, IReadOnlyList<ComponenteRequest> componentes, CancellationToken cancellationToken)
    {
        if (componentes.Count == 0)
        {
            return;
        }

        var ids = componentes.Select(c => c.ProductoId).ToList();
        if (ids.Distinct().Count() != ids.Count)
        {
            throw new ValidacionException("Hay productos repetidos en la lista de productos a descontar.");
        }

        if (id is not null && ids.Contains(id.Value))
        {
            throw new ValidacionException("Un producto no puede descontarse a sí mismo.");
        }

        var encontrados = (await repositorio.ObtenerVariosAsync(ids, cancellationToken)).ToDictionary(p => p.Id);
        foreach (var componenteId in ids)
        {
            if (!encontrados.TryGetValue(componenteId, out var componente))
            {
                throw new ValidacionException($"No existe el producto {componenteId}.");
            }

            if (!componente.Activo)
            {
                throw new ValidacionException($"{componente.Nombre} está inactivo; no se puede descontar.");
            }

            if (componente.EsCompuesto)
            {
                throw new ValidacionException(
                    $"{componente.Nombre} también descuenta otros productos. Elige solo productos con stock propio.");
            }
        }

        if (id is null)
        {
            return;
        }

        var usadoEn = await repositorio.UsadoComoComponenteEnAsync(id.Value, cancellationToken);
        if (usadoEn.Count > 0)
        {
            throw new ValidacionException(
                $"Este producto se descuenta al vender {string.Join(", ", usadoEn)}; no puede descontar otros productos.");
        }

        var stock = await repositorio.StockAsync(id.Value, cancellationToken);
        if (stock > 0)
        {
            throw new ValidacionException(
                $"Este producto tiene {(stock == 1 ? "1 unidad" : $"{stock} unidades")} en stock. " +
                "Ajusta su stock a 0 en Inventario antes de hacer que descuente otros productos.");
        }
    }

    private static bool CambianComponentes(IReadOnlyList<ComponenteDto> actuales, IReadOnlyList<ComponenteRequest> nuevos) =>
        !actuales.Select(c => (c.ProductoId, c.Cantidad)).ToHashSet()
            .SetEquals(nuevos.Select(c => (c.ProductoId, c.Cantidad)));

    private static Producto AProducto(long id, GuardarProductoRequest request) => new()
    {
        Id = id,
        CategoriaId = request.CategoriaId,
        Nombre = request.Nombre.Trim(),
        Presentacion = string.IsNullOrWhiteSpace(request.Presentacion) ? null : request.Presentacion.Trim(),
        PrecioVenta = request.PrecioVenta,
        PrecioLocal = request.PrecioLocal,
        ImagenUrl = string.IsNullOrWhiteSpace(request.ImagenUrl) ? null : request.ImagenUrl.Trim(),
        Activo = request.Activo,
    };

    private static NoEncontradoException NoEncontrado(long id) => new($"No existe el producto {id}.");
}
