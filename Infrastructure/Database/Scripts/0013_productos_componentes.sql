-- Productos compuestos: un producto (Michelada, Combo…) que al venderse descuenta otros productos del inventario.
-- El compuesto no maneja stock propio: solo se descuentan sus componentes (cantidad × unidades vendidas).
-- Un solo nivel: un componente no puede ser compuesto (se valida en la aplicación).

CREATE TABLE gomorra.productos_componentes (
    producto_id    bigint  NOT NULL REFERENCES gomorra.productos (id),
    componente_id  bigint  NOT NULL REFERENCES gomorra.productos (id),
    cantidad       integer NOT NULL CHECK (cantidad BETWEEN 1 AND 99),

    PRIMARY KEY (producto_id, componente_id),
    CONSTRAINT productos_componentes_no_si_mismo CHECK (producto_id <> componente_id)
);

CREATE INDEX productos_componentes_componente_idx ON gomorra.productos_componentes (componente_id);
