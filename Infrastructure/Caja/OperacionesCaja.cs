using System.Data.Common;
using System.Globalization;
using Application.Caja;
using Application.Common;
using Dapper;

namespace Infrastructure.Caja;

/// <summary>
/// Pasos compartidos por la venta directa y el cobro de cuentas, siempre dentro de la transacción del llamador.
/// Orden de bloqueo en todas las operaciones: caja → cuenta → productos → inventario (por id ascendente).
/// </summary>
internal static class OperacionesCaja
{
    private static readonly CultureInfo Colombia = CultureInfo.GetCultureInfo("es-CO");

    /// <summary>Bloquea la fila de la caja (FOR SHARE / FOR UPDATE) y exige que exista y esté abierta.</summary>
    public static async Task BloquearCajaAbiertaAsync(
        DbConnection connection,
        DbTransaction transaction,
        long cajaId,
        string bloqueo,
        CancellationToken cancellationToken,
        string mensajeCerrada = "La caja está cerrada.")
    {
        var estado = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
            $"SELECT estado FROM gomorra.cajas WHERE id = @Id {bloqueo}",
            new { Id = cajaId }, transaction, cancellationToken: cancellationToken))
            ?? throw new NoEncontradoException($"No existe la caja {cajaId}.");

        if (estado != EstadosCaja.Abierta)
        {
            throw new ConflictoException(mensajeCerrada);
        }
    }

    /// <summary>Bloquea el producto (FOR SHARE) y exige que exista y esté activo.</summary>
    public static async Task<ProductoVenta> BloquearProductoActivoAsync(
        DbConnection connection, DbTransaction transaction, long productoId, CancellationToken cancellationToken)
    {
        var producto = await connection.QuerySingleOrDefaultAsync<ProductoVenta>(new CommandDefinition(
            "SELECT nombre, precio_venta, precio_local, activo FROM gomorra.productos WHERE id = @Id FOR SHARE",
            new { Id = productoId }, transaction, cancellationToken: cancellationToken))
            ?? throw new NoEncontradoException($"No existe el producto {productoId}.");

        if (!producto.Activo)
        {
            throw new ConflictoException($"{producto.Nombre} está inactivo y no se puede vender.");
        }

        return producto;
    }

    /// <summary>Asegura la fila de inventario del producto, la bloquea y devuelve su stock.</summary>
    public static async Task<int> BloquearStockAsync(
        DbConnection connection, DbTransaction transaction, long productoId, CancellationToken cancellationToken)
    {
        await connection.ExecuteAsync(new CommandDefinition(
            "INSERT INTO gomorra.inventario (producto_id) VALUES (@ProductoId) ON CONFLICT (producto_id) DO NOTHING",
            new { ProductoId = productoId }, transaction, cancellationToken: cancellationToken));

        return await connection.ExecuteScalarAsync<int>(new CommandDefinition(
            "SELECT stock FROM gomorra.inventario WHERE producto_id = @ProductoId FOR UPDATE",
            new { ProductoId = productoId }, transaction, cancellationToken: cancellationToken));
    }

    /// <summary>
    /// Unidades del producto pedidas en cuentas abiertas (sin descontar aún del stock), opcionalmente sin contar una cuenta.
    /// Llamar con la fila de inventario ya bloqueada: así las cuentas y ventas del producto quedan en fila.
    /// </summary>
    /// <remarks>
    /// Cuenta el producto pedido directamente y también a través de productos compuestos que lo descuentan
    /// (una Michelada en una cuenta aparta 1 Cerveza).
    /// </remarks>
    public static Task<int> EnCuentasAsync(
        DbConnection connection, DbTransaction transaction, long productoId, long? excluirCuentaId, CancellationToken cancellationToken) =>
        connection.ExecuteScalarAsync<int>(new CommandDefinition(
            """
            SELECT COALESCE(SUM(d.cantidad * u.por_unidad), 0)::int
            FROM gomorra.cuentas_detalle d
            JOIN gomorra.cuentas c ON c.id = d.cuenta_id
            JOIN (
                SELECT @ProductoId::bigint AS producto_id, 1 AS por_unidad
                UNION ALL
                SELECT producto_id, cantidad FROM gomorra.productos_componentes WHERE componente_id = @ProductoId
            ) u ON u.producto_id = d.producto_id
            WHERE c.estado = 'abierta'
              AND (@Excluir::bigint IS NULL OR c.id <> @Excluir)
            """,
            new { ProductoId = productoId, Excluir = excluirCuentaId }, transaction, cancellationToken: cancellationToken));

    /// <summary>
    /// Convierte lo vendido en unidades a descontar por producto con stock: un compuesto se reemplaza por sus
    /// componentes (cantidad × unidades) y un producto normal queda igual. Suma por producto y ordena por id
    /// (el orden de bloqueo). Llamar con los productos vendidos ya bloqueados, para leer su configuración estable.
    /// </summary>
    public static async Task<SortedDictionary<long, int>> DemandaStockAsync(
        DbConnection connection, DbTransaction transaction, IReadOnlyCollection<ItemVenta> items, CancellationToken cancellationToken)
    {
        var ids = items.Select(i => i.ProductoId).Distinct().ToArray();
        var componentes = (await connection.QueryAsync<ComponenteFila>(new CommandDefinition(
            "SELECT producto_id, componente_id, cantidad FROM gomorra.productos_componentes WHERE producto_id = ANY(@Ids)",
            new { Ids = ids }, transaction, cancellationToken: cancellationToken))).ToLookup(c => c.ProductoId);

        var demanda = new SortedDictionary<long, int>();
        foreach (var item in items)
        {
            var suyos = componentes[item.ProductoId].ToList();
            if (suyos.Count == 0)
            {
                Sumar(item.ProductoId, item.Cantidad);
                continue;
            }

            foreach (var componente in suyos)
            {
                Sumar(componente.ComponenteId, componente.Cantidad * item.Cantidad);
            }
        }

        return demanda;

        void Sumar(long productoId, int cantidad) =>
            demanda[productoId] = demanda.GetValueOrDefault(productoId) + cantidad;
    }

    /// <summary>Mensaje de falta de stock que explica cuánto está apartado en cuentas.</summary>
    public static ConflictoException SinDisponible(string producto, int disponible, int enCuentas) =>
        new(enCuentas > 0
            ? $"No hay suficiente {producto}: solo quedan {Unidades(Math.Max(disponible, 0))} disponibles ({enCuentas} en cuentas abiertas)."
            : $"No hay suficiente stock de {producto}: solo hay {Unidades(Math.Max(disponible, 0))}.");

    /// <summary>
    /// Registra la venta (precio actual de cada producto: el del local si es el cobro de una cuenta) y descuenta el inventario. La caja ya debe estar bloqueada.
    /// Valida contra lo disponible: stock menos lo pedido en cuentas abiertas, sin contar <paramref name="cuentaId"/>
    /// (al cobrar una cuenta, lo suyo ya estaba apartado).
    /// Con <paramref name="permitirSinStock"/> (venta hecha sin internet, ya cobrada) no se rechaza por falta de
    /// stock: se descuenta hasta 0 y la venta queda marcada sin_stock.
    /// </summary>
    public static async Task<long> RegistrarVentaAsync(
        DbConnection connection,
        DbTransaction transaction,
        long cajaId,
        Pago pago,
        IReadOnlyList<ItemVenta> items,
        long? cuentaId,
        CancellationToken cancellationToken,
        bool permitirSinStock = false)
    {
        // Primero se bloquean y validan los productos vendidos (en orden de id)…
        var lineas = new List<(ItemVenta Item, decimal Precio)>();
        foreach (var item in items.OrderBy(i => i.ProductoId))
        {
            var producto = await BloquearProductoActivoAsync(connection, transaction, item.ProductoId, cancellationToken);

            // Cobro de cuenta = consumo en el local: se usa el precio del local.
            lineas.Add((item, cuentaId is null ? producto.PrecioVenta : producto.PrecioLocal));
        }

        // …y luego lo que se descuenta del inventario: los compuestos descuentan sus componentes.
        var demanda = await DemandaStockAsync(connection, transaction, items, cancellationToken);
        // Por producto con stock: cuánto se descuenta y el stock bloqueado.
        var descuentos = new List<(long ProductoId, int Cantidad, int Stock)>();
        var sinStock = false;
        foreach (var (productoId, cantidad) in demanda)
        {
            var producto = await BloquearProductoActivoAsync(connection, transaction, productoId, cancellationToken);
            var stock = await BloquearStockAsync(connection, transaction, productoId, cancellationToken);
            var enCuentas = await EnCuentasAsync(connection, transaction, productoId, cuentaId, cancellationToken);

            var descontar = cantidad;
            if (cantidad > stock - enCuentas)
            {
                if (!permitirSinStock)
                {
                    throw SinDisponible(producto.Nombre, stock - enCuentas, enCuentas);
                }

                // Ya se cobró sin conexión: se registra igual, sin dejar el stock negativo.
                sinStock = true;
                descontar = Math.Min(cantidad, stock);
            }

            descuentos.Add((productoId, descontar, stock));
        }

        var total = lineas.Sum(l => l.Item.Cantidad * l.Precio);
        var (efectivo, transferencia) = Repartir(pago, total);

        var ventaId = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            """
            INSERT INTO gomorra.ventas (caja_id, metodo_pago, total, pago_efectivo, pago_transferencia, sin_stock)
            VALUES (@CajaId, @MetodoPago, @Total, @Efectivo, @Transferencia, @SinStock)
            RETURNING id
            """,
            new
            {
                CajaId = cajaId,
                MetodoPago = pago.Metodo,
                Total = total,
                Efectivo = efectivo,
                Transferencia = transferencia,
                SinStock = sinStock,
            },
            transaction, cancellationToken: cancellationToken));

        // El detalle guarda lo vendido (el compuesto, con su precio); el inventario, lo descontado.
        foreach (var (item, precio) in lineas)
        {
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO gomorra.ventas_detalle (venta_id, producto_id, cantidad, precio_unitario)
                VALUES (@VentaId, @ProductoId, @Cantidad, @Precio)
                """,
                new { VentaId = ventaId, item.ProductoId, item.Cantidad, Precio = precio },
                transaction, cancellationToken: cancellationToken));
        }

        foreach (var (productoId, cantidad, stock) in descuentos.Where(d => d.Cantidad > 0))
        {
            await MoverStockAsync(
                connection, transaction, productoId, "venta", -cantidad, stock, ventaId, cancellationToken);
        }

        return ventaId;
    }

    /// <summary>Aplica el cambio al stock (ya bloqueado) y deja el movimiento enlazado a la venta.</summary>
    public static async Task MoverStockAsync(
        DbConnection connection,
        DbTransaction transaction,
        long productoId,
        string tipo,
        int cantidad,
        int stockActual,
        long ventaId,
        CancellationToken cancellationToken)
    {
        var stockResultante = stockActual + cantidad;

        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE gomorra.inventario
            SET stock = @StockResultante, actualizado_en = now()
            WHERE producto_id = @ProductoId
            """,
            new { ProductoId = productoId, StockResultante = stockResultante },
            transaction, cancellationToken: cancellationToken));

        await connection.ExecuteAsync(new CommandDefinition(
            """
            INSERT INTO gomorra.movimientos_inventario (producto_id, tipo, cantidad, stock_resultante, venta_id)
            VALUES (@ProductoId, @Tipo, @Cantidad, @StockResultante, @VentaId)
            """,
            new { ProductoId = productoId, Tipo = tipo, Cantidad = cantidad, StockResultante = stockResultante, VentaId = ventaId },
            transaction, cancellationToken: cancellationToken));
    }

    /// <summary>Cuánto entra por cada medio. En mixto los montos deben sumar exactamente el total.</summary>
    private static (decimal Efectivo, decimal Transferencia) Repartir(Pago pago, decimal total)
    {
        switch (pago.Metodo)
        {
            case MetodosPago.Efectivo:
                return (total, 0);
            case MetodosPago.Transferencia:
                return (0, total);
            default:
                var efectivo = pago.Efectivo ?? 0;
                var transferencia = pago.Transferencia ?? 0;
                var diferencia = total - (efectivo + transferencia);
                if (diferencia != 0)
                {
                    throw new ValidacionException(diferencia > 0
                        ? $"El pago mixto no cubre el total de {Pesos(total)}: faltan {Pesos(diferencia)}."
                        : $"El pago mixto supera el total de {Pesos(total)} por {Pesos(-diferencia)}.");
                }

                return (efectivo, transferencia);
        }
    }

    public static string Unidades(int n) => n == 1 ? "1 unidad" : $"{n} unidades";

    public static string Pesos(decimal valor) => valor.ToString("C0", Colombia);

    private sealed class ComponenteFila
    {
        public long ProductoId { get; init; }
        public long ComponenteId { get; init; }
        public int Cantidad { get; init; }
    }

    public sealed class ProductoVenta
    {
        public string Nombre { get; init; } = string.Empty;
        public decimal PrecioVenta { get; init; }
        public decimal PrecioLocal { get; init; }
        public bool Activo { get; init; }
    }
}
