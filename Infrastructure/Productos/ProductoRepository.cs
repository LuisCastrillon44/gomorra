using System.Data.Common;
using Application.Abstractions.Data;
using Application.Productos;
using Dapper;
using Domain.Productos;
using Infrastructure.Data;

namespace Infrastructure.Productos;

internal sealed class ProductoRepository(IDbConnectionFactory connectionFactory) : IProductoRepository
{
    private const string Select = """
        SELECT p.id, p.categoria_id, c.nombre AS categoria_nombre, p.nombre, p.presentacion,
               p.precio_venta, p.precio_local, p.imagen_url, p.activo,
               EXISTS (SELECT 1 FROM gomorra.productos_componentes pc WHERE pc.producto_id = p.id) AS es_compuesto,
               p.creado_en, p.actualizado_en
        FROM gomorra.productos p
        JOIN gomorra.categorias c ON c.id = p.categoria_id
        """;

    public async Task<IReadOnlyList<ProductoDto>> ListarAsync(ProductoFiltro filtro, CancellationToken cancellationToken)
    {
        var condiciones = new List<string>();
        var parametros = new DynamicParameters();

        if (!filtro.IncluirInactivos)
        {
            condiciones.Add("p.activo");
        }

        if (filtro.CategoriaId is { } categoriaId)
        {
            condiciones.Add("p.categoria_id = @CategoriaId");
            parametros.Add("CategoriaId", categoriaId);
        }

        if (!string.IsNullOrWhiteSpace(filtro.Buscar))
        {
            condiciones.Add("p.nombre ILIKE @Patron");
            parametros.Add("Patron", PostgresErrores.PatronContiene(filtro.Buscar.Trim()));
        }

        var where = condiciones.Count > 0 ? "WHERE " + string.Join(" AND ", condiciones) : string.Empty;
        var sql = $"{Select}\n{where}\nORDER BY lower(p.nombre), lower(p.presentacion) NULLS FIRST";

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        var filas = await connection.QueryAsync<ProductoDto>(
            new CommandDefinition(sql, parametros, cancellationToken: cancellationToken));
        return filas.AsList();
    }

    public async Task<ProductoDto?> ObtenerAsync(long id, CancellationToken cancellationToken)
    {
        var sql = $"{Select}\nWHERE p.id = @Id";

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        var producto = await connection.QuerySingleOrDefaultAsync<ProductoDto>(
            new CommandDefinition(sql, new { Id = id }, cancellationToken: cancellationToken));

        if (producto is { EsCompuesto: true })
        {
            var componentes = await connection.QueryAsync<ComponenteDto>(new CommandDefinition(
                """
                SELECT p.id AS producto_id, p.nombre, p.presentacion, p.imagen_url, p.activo, pc.cantidad
                FROM gomorra.productos_componentes pc
                JOIN gomorra.productos p ON p.id = pc.componente_id
                WHERE pc.producto_id = @Id
                ORDER BY lower(p.nombre), lower(p.presentacion) NULLS FIRST
                """,
                new { Id = id }, cancellationToken: cancellationToken));
            producto.Componentes = componentes.AsList();
        }

        return producto;
    }

    public async Task<long> CrearAsync(
        Producto producto, IReadOnlyList<ComponenteRequest> componentes, CancellationToken cancellationToken)
    {
        const string sql = """
            INSERT INTO gomorra.productos
                (categoria_id, nombre, presentacion, precio_venta, precio_local, imagen_url, activo)
            VALUES
                (@CategoriaId, @Nombre, @Presentacion, @PrecioVenta, @PrecioLocal, @ImagenUrl, @Activo)
            RETURNING id
            """;

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var id = await connection.ExecuteScalarAsync<long>(
            new CommandDefinition(sql, producto, transaction, cancellationToken: cancellationToken));
        await GuardarComponentesAsync(connection, transaction, id, componentes, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return id;
    }

    public async Task<bool> ActualizarAsync(
        Producto producto, IReadOnlyList<ComponenteRequest> componentes, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE gomorra.productos
            SET categoria_id = @CategoriaId,
                nombre = @Nombre,
                presentacion = @Presentacion,
                precio_venta = @PrecioVenta,
                precio_local = @PrecioLocal,
                imagen_url = @ImagenUrl,
                activo = @Activo,
                actualizado_en = now()
            WHERE id = @Id
            """;

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        if (await connection.ExecuteAsync(
                new CommandDefinition(sql, producto, transaction, cancellationToken: cancellationToken)) == 0)
        {
            return false;
        }

        await GuardarComponentesAsync(connection, transaction, producto.Id, componentes, cancellationToken);

        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<bool> DesactivarAsync(long id, CancellationToken cancellationToken)
    {
        const string sql = """
            UPDATE gomorra.productos
            SET activo = false, actualizado_en = now()
            WHERE id = @Id
            """;

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteAsync(
            new CommandDefinition(sql, new { Id = id }, cancellationToken: cancellationToken)) > 0;
    }

    public async Task<IReadOnlyList<ProductoDto>> ObtenerVariosAsync(
        IReadOnlyCollection<long> ids, CancellationToken cancellationToken)
    {
        var sql = $"{Select}\nWHERE p.id = ANY(@Ids)";

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        var filas = await connection.QueryAsync<ProductoDto>(
            new CommandDefinition(sql, new { Ids = ids.ToArray() }, cancellationToken: cancellationToken));
        return filas.AsList();
    }

    public async Task<IReadOnlyList<string>> UsadoComoComponenteEnAsync(long id, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT p.nombre
            FROM gomorra.productos_componentes pc
            JOIN gomorra.productos p ON p.id = pc.producto_id
            WHERE pc.componente_id = @Id
            ORDER BY lower(p.nombre)
            """;

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        var filas = await connection.QueryAsync<string>(
            new CommandDefinition(sql, new { Id = id }, cancellationToken: cancellationToken));
        return filas.AsList();
    }

    public async Task<int> StockAsync(long id, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT COALESCE((SELECT stock FROM gomorra.inventario WHERE producto_id = @Id), 0)",
            new { Id = id }, cancellationToken: cancellationToken));
    }

    public async Task<bool> EnCuentaAbiertaAsync(long id, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT EXISTS (
                SELECT 1
                FROM gomorra.cuentas_detalle d
                JOIN gomorra.cuentas c ON c.id = d.cuenta_id
                WHERE c.estado = 'abierta' AND d.producto_id = @Id
            )
            """;

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        return await connection.ExecuteScalarAsync<bool>(
            new CommandDefinition(sql, new { Id = id }, cancellationToken: cancellationToken));
    }

    /// <summary>Reemplaza los componentes del producto (vacío = deja de ser compuesto).</summary>
    private static async Task GuardarComponentesAsync(
        DbConnection connection,
        DbTransaction transaction,
        long productoId,
        IReadOnlyList<ComponenteRequest> componentes,
        CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            "DELETE FROM gomorra.productos_componentes WHERE producto_id = @ProductoId",
            new { ProductoId = productoId }, transaction, cancellationToken: cancellationToken));

        foreach (var componente in componentes)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO gomorra.productos_componentes (producto_id, componente_id, cantidad)
                VALUES (@ProductoId, @ComponenteId, @Cantidad)
                """,
                new { ProductoId = productoId, ComponenteId = componente.ProductoId, componente.Cantidad },
                transaction, cancellationToken: cancellationToken));
        }
    }
}
