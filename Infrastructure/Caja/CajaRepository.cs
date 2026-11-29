using System.Data.Common;
using Application.Abstractions.Data;
using Application.Caja;
using Application.Common;
using Dapper;
using Infrastructure.Data;
using static Infrastructure.Caja.OperacionesCaja;

namespace Infrastructure.Caja;

internal sealed class CajaRepository(IDbConnectionFactory connectionFactory) : ICajaRepository
{
    // Resumen calculado sobre ventas no anuladas y movimientos de efectivo.
    // En una caja cerrada el esperado es el guardado al cerrar (foto del arqueo).
    private const string Select = """
        SELECT c.id, c.estado, c.base_inicial, c.abierta_en, c.cerrada_en,
               v.ventas_efectivo, v.ventas_transferencia, v.cantidad_ventas,
               m.entradas, m.salidas,
               COALESCE(c.efectivo_esperado, c.base_inicial + v.ventas_efectivo + m.entradas - m.salidas) AS efectivo_esperado,
               c.efectivo_contado, c.nota_cierre
        FROM gomorra.cajas c
        CROSS JOIN LATERAL (
            SELECT COALESCE(SUM(pago_efectivo), 0) AS ventas_efectivo,
                   COALESCE(SUM(pago_transferencia), 0) AS ventas_transferencia,
                   COUNT(*)::int AS cantidad_ventas
            FROM gomorra.ventas
            WHERE caja_id = c.id AND NOT anulada
        ) v
        CROSS JOIN LATERAL (
            SELECT COALESCE(SUM(monto) FILTER (WHERE tipo = 'entrada'), 0) AS entradas,
                   COALESCE(SUM(monto) FILTER (WHERE tipo = 'salida'), 0) AS salidas
            FROM gomorra.movimientos_caja
            WHERE caja_id = c.id
        ) m
        """;

    private const string SelectVenta = """
        SELECT id, caja_id, metodo_pago, total, pago_efectivo, pago_transferencia, anulada, anulada_en, creado_en, sin_stock
        FROM gomorra.ventas
        """;

    private const string SelectDetalle = """
        SELECT d.venta_id, d.producto_id, p.nombre AS producto_nombre, p.presentacion,
               d.cantidad, d.precio_unitario, d.subtotal
        FROM gomorra.ventas_detalle d
        JOIN gomorra.productos p ON p.id = d.producto_id
        """;

    private const string SelectMovimiento = """
        SELECT id, caja_id, tipo, monto, motivo, creado_en
        FROM gomorra.movimientos_caja
        """;

    private static readonly Dictionary<string, string> MensajesUnicos = new()
    {
        ["cajas_una_abierta"] = "Ya hay una caja abierta. Ciérrala antes de abrir otra.",
    };

    // ---------- Cajas ----------

    public async Task<CajaDto?> ObtenerAsync(long id, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        return await ObtenerAsync(connection, null, id, cancellationToken);
    }

    public async Task<CajaDto?> ObtenerAbiertaAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<CajaDto>(new CommandDefinition(
            $"{Select}\nWHERE c.estado = 'abierta'", cancellationToken: cancellationToken));
    }

    public async Task<IReadOnlyList<CajaDto>> ListarCerradasAsync(int limite, CancellationToken cancellationToken)
    {
        var sql = $"{Select}\nWHERE c.estado = 'cerrada'\nORDER BY c.abierta_en DESC, c.id DESC\nLIMIT @Limite";

        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        var filas = await connection.QueryAsync<CajaDto>(
            new CommandDefinition(sql, new { Limite = limite }, cancellationToken: cancellationToken));
        return filas.AsList();
    }

    public async Task<long> AbrirAsync(decimal baseInicial, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        return await PostgresErrores.TraducirUnicosAsync(
            () => connection.ExecuteScalarAsync<long>(new CommandDefinition(
                "INSERT INTO gomorra.cajas (base_inicial) VALUES (@BaseInicial) RETURNING id",
                new { BaseInicial = baseInicial }, cancellationToken: cancellationToken)),
            MensajesUnicos);
    }

    public async Task CerrarAsync(long id, decimal efectivoContado, string? nota, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        // FOR UPDATE espera a que terminen las ventas en curso (que toman la caja con FOR SHARE).
        await BloquearCajaAbiertaAsync(connection, transaction, id, "FOR UPDATE", cancellationToken);

        // Las cuentas abiertas son ventas pendientes: si se cerrara la caja, el arqueo no cuadraría.
        var abiertas = (await connection.QueryAsync<string>(new CommandDefinition(
            "SELECT nombre FROM gomorra.cuentas WHERE caja_id = @Id AND estado = 'abierta' ORDER BY abierta_en",
            new { Id = id }, transaction, cancellationToken: cancellationToken))).AsList();
        if (abiertas.Count > 0)
        {
            var cuantas = abiertas.Count == 1 ? "Hay 1 cuenta abierta" : $"Hay {abiertas.Count} cuentas abiertas";
            throw new ConflictoException(
                $"{cuantas} ({string.Join(", ", abiertas)}). Cóbralas o anúlalas antes de cerrar la caja.");
        }

        var caja = (await ObtenerAsync(connection, transaction, id, cancellationToken))!;

        await connection.ExecuteAsync(new CommandDefinition(
            """
            UPDATE gomorra.cajas
            SET estado = 'cerrada', cerrada_en = now(),
                efectivo_esperado = @EfectivoEsperado, efectivo_contado = @EfectivoContado, nota_cierre = @Nota
            WHERE id = @Id
            """,
            new { Id = id, caja.EfectivoEsperado, EfectivoContado = efectivoContado, Nota = nota },
            transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
    }

    // ---------- Ventas ----------

    public async Task<IReadOnlyList<VentaDto>> ListarVentasAsync(long cajaId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);

        var ventas = (await connection.QueryAsync<VentaDto>(new CommandDefinition(
            $"{SelectVenta}\nWHERE caja_id = @CajaId\nORDER BY creado_en DESC, id DESC",
            new { CajaId = cajaId }, cancellationToken: cancellationToken))).AsList();

        var detalle = await connection.QueryAsync<VentaDetalleDto>(new CommandDefinition(
            $"{SelectDetalle}\nJOIN gomorra.ventas v ON v.id = d.venta_id\nWHERE v.caja_id = @CajaId\nORDER BY d.id",
            new { CajaId = cajaId }, cancellationToken: cancellationToken));

        var porVenta = ventas.ToDictionary(v => v.Id);
        foreach (var item in detalle)
        {
            porVenta[item.VentaId].Items.Add(item);
        }

        return ventas;
    }

    public async Task<VentaDto?> ObtenerVentaAsync(long ventaId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);

        var venta = await connection.QuerySingleOrDefaultAsync<VentaDto>(new CommandDefinition(
            $"{SelectVenta}\nWHERE id = @Id", new { Id = ventaId }, cancellationToken: cancellationToken));
        if (venta is null) return null;

        var detalle = await connection.QueryAsync<VentaDetalleDto>(new CommandDefinition(
            $"{SelectDetalle}\nWHERE d.venta_id = @Id\nORDER BY d.id",
            new { Id = ventaId }, cancellationToken: cancellationToken));
        venta.Items.AddRange(detalle);
        return venta;
    }

    public async Task<long> RegistrarVentaAsync(
        long cajaId,
        Pago pago,
        IReadOnlyList<ItemVenta> items,
        VentaSinConexion? sinConexion,
        CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        if (sinConexion is not null)
        {
            // Dos envíos simultáneos de la misma venta esperan en fila; el segundo encuentra la primera.
            await connection.ExecuteAsync(new CommandDefinition(
                "SELECT pg_advisory_xact_lock(hashtextextended(@IdLocal::text, 0))",
                new { sinConexion.IdLocal }, transaction, cancellationToken: cancellationToken));

            var existente = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
                "SELECT id FROM gomorra.ventas WHERE id_local = @IdLocal",
                new { sinConexion.IdLocal }, transaction, cancellationToken: cancellationToken));
            if (existente is { } id)
            {
                await transaction.CommitAsync(cancellationToken);
                return id;
            }

            // Si su caja se cerró mientras el celular estaba sin internet, la venta va a la caja abierta.
            var estado = await connection.ExecuteScalarAsync<string?>(new CommandDefinition(
                "SELECT estado FROM gomorra.cajas WHERE id = @Id",
                new { Id = cajaId }, transaction, cancellationToken: cancellationToken));
            if (estado != EstadosCaja.Abierta)
            {
                cajaId = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
                    "SELECT id FROM gomorra.cajas WHERE estado = 'abierta'",
                    transaction: transaction, cancellationToken: cancellationToken))
                    ?? throw new ConflictoException(
                        "No hay una caja abierta para registrar la venta hecha sin conexión. Abre la caja y se enviará sola.");
            }
        }

        // FOR SHARE: varias ventas pueden ir a la vez, pero el cierre espera a que terminen.
        await BloquearCajaAbiertaAsync(connection, transaction, cajaId, "FOR SHARE", cancellationToken);
        var ventaId = await OperacionesCaja.RegistrarVentaAsync(
            connection, transaction, cajaId, pago, items, cuentaId: null, cancellationToken,
            permitirSinStock: sinConexion is not null);

        if (sinConexion is not null)
        {
            // La hora de la venta es la del celular, dentro del turno de la caja y nunca en el futuro.
            await connection.ExecuteAsync(new CommandDefinition(
                """
                UPDATE gomorra.ventas v
                SET id_local = @IdLocal,
                    creado_en = CASE WHEN @VendidaEn::timestamptz IS NULL THEN v.creado_en
                                     ELSE LEAST(now(), GREATEST(@VendidaEn::timestamptz, c.abierta_en)) END
                FROM gomorra.cajas c
                WHERE v.id = @Id AND c.id = v.caja_id
                """,
                new { Id = ventaId, sinConexion.IdLocal, VendidaEn = sinConexion.VendidaEn?.UtcDateTime },
                transaction, cancellationToken: cancellationToken));
        }

        await transaction.CommitAsync(cancellationToken);
        return ventaId;
    }

    public async Task AnularVentaAsync(long ventaId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        var cajaId = await connection.ExecuteScalarAsync<long?>(new CommandDefinition(
            "SELECT caja_id FROM gomorra.ventas WHERE id = @Id",
            new { Id = ventaId }, transaction, cancellationToken: cancellationToken))
            ?? throw new NoEncontradoException($"No existe la venta {ventaId}.");

        // Siempre se bloquea primero la caja y luego lo demás, igual que en las otras operaciones.
        await BloquearCajaAbiertaAsync(
            connection, transaction, cajaId, "FOR UPDATE", cancellationToken,
            mensajeCerrada: "La venta es de una caja cerrada y ya no se puede anular.");

        var venta = await connection.QuerySingleAsync<VentaBloqueada>(new CommandDefinition(
            "SELECT anulada, pago_efectivo FROM gomorra.ventas WHERE id = @Id FOR UPDATE",
            new { Id = ventaId }, transaction, cancellationToken: cancellationToken));

        if (venta.Anulada)
        {
            throw new ConflictoException("La venta ya está anulada.");
        }

        if (venta.PagoEfectivo > 0)
        {
            var caja = (await ObtenerAsync(connection, transaction, cajaId, cancellationToken))!;
            if (venta.PagoEfectivo > caja.EfectivoEsperado)
            {
                throw new ConflictoException(
                    $"No hay suficiente efectivo en caja para devolver la venta: hay {Pesos(caja.EfectivoEsperado)}.");
            }
        }

        // Se devuelve exactamente lo que la venta descontó (con productos compuestos son sus componentes,
        // aunque la configuración haya cambiado después).
        var detalle = await connection.QueryAsync<LineaAnulada>(new CommandDefinition(
            """
            SELECT producto_id, (-SUM(cantidad))::int AS cantidad
            FROM gomorra.movimientos_inventario
            WHERE venta_id = @Id AND tipo = 'venta'
            GROUP BY producto_id
            ORDER BY producto_id
            """,
            new { Id = ventaId }, transaction, cancellationToken: cancellationToken));

        foreach (var linea in detalle)
        {
            var stock = await BloquearStockAsync(connection, transaction, linea.ProductoId, cancellationToken);
            await MoverStockAsync(
                connection, transaction, linea.ProductoId, "anulacion_venta", linea.Cantidad, stock, ventaId, cancellationToken);
        }

        await connection.ExecuteAsync(new CommandDefinition(
            "UPDATE gomorra.ventas SET anulada = true, anulada_en = now() WHERE id = @Id",
            new { Id = ventaId }, transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
    }

    // ---------- Movimientos de efectivo ----------

    public async Task<IReadOnlyList<MovimientoCajaDto>> ListarMovimientosAsync(long cajaId, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        var filas = await connection.QueryAsync<MovimientoCajaDto>(new CommandDefinition(
            $"{SelectMovimiento}\nWHERE caja_id = @CajaId\nORDER BY creado_en DESC, id DESC",
            new { CajaId = cajaId }, cancellationToken: cancellationToken));
        return filas.AsList();
    }

    public async Task<MovimientoCajaDto?> ObtenerMovimientoAsync(long id, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        return await connection.QuerySingleOrDefaultAsync<MovimientoCajaDto>(new CommandDefinition(
            $"{SelectMovimiento}\nWHERE id = @Id", new { Id = id }, cancellationToken: cancellationToken));
    }

    public async Task<long> RegistrarMovimientoAsync(
        long cajaId, string tipo, decimal monto, string motivo, CancellationToken cancellationToken)
    {
        await using var connection = await connectionFactory.OpenConnectionAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await BloquearCajaAbiertaAsync(connection, transaction, cajaId, "FOR UPDATE", cancellationToken);

        if (tipo == TiposMovimientoCaja.Salida)
        {
            var caja = (await ObtenerAsync(connection, transaction, cajaId, cancellationToken))!;
            if (monto > caja.EfectivoEsperado)
            {
                throw new ConflictoException(
                    $"No hay suficiente efectivo en caja: hay {Pesos(caja.EfectivoEsperado)}.");
            }
        }

        var id = await connection.ExecuteScalarAsync<long>(new CommandDefinition(
            """
            INSERT INTO gomorra.movimientos_caja (caja_id, tipo, monto, motivo)
            VALUES (@CajaId, @Tipo, @Monto, @Motivo)
            RETURNING id
            """,
            new { CajaId = cajaId, Tipo = tipo, Monto = monto, Motivo = motivo },
            transaction, cancellationToken: cancellationToken));

        await transaction.CommitAsync(cancellationToken);
        return id;
    }

    // ---------- Apoyo ----------

    private static Task<CajaDto?> ObtenerAsync(
        DbConnection connection, DbTransaction? transaction, long id, CancellationToken cancellationToken) =>
        connection.QuerySingleOrDefaultAsync<CajaDto>(new CommandDefinition(
            $"{Select}\nWHERE c.id = @Id", new { Id = id }, transaction, cancellationToken: cancellationToken));

    private sealed class VentaBloqueada
    {
        public bool Anulada { get; init; }
        public decimal PagoEfectivo { get; init; }
    }

    private sealed class LineaAnulada
    {
        public long ProductoId { get; init; }
        public int Cantidad { get; init; }
    }

}
