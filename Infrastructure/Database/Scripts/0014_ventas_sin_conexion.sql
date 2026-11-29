-- Ventas hechas sin internet: el celular las guarda y las envía al volver la conexión.
-- id_local: identificador generado en el celular; si la misma venta llega dos veces (reintento), no se duplica.
-- sin_stock: la venta se registró aunque ya no alcanzaba el stock (otro celular vendió lo mismo, o el inventario
--            estaba desfasado). El stock se descuenta hasta 0 y la venta queda marcada para revisar.

ALTER TABLE gomorra.ventas
    ADD COLUMN id_local  uuid    NULL,
    ADD COLUMN sin_stock boolean NOT NULL DEFAULT false;

ALTER TABLE gomorra.ventas
    ADD CONSTRAINT ventas_id_local_unico UNIQUE (id_local);
