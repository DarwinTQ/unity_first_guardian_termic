"""Pruebas del pipeline y del buffer del Edge (sin broker ni API).

    docker compose run --rm edge python -m pytest -q pruebas
"""

from __future__ import annotations

import json
from dataclasses import replace
from datetime import datetime, timedelta, timezone

import edge.__main__ as servicio
from comun.stream import ReglaUmbral, Ventana
from edge.buffer import Buffer
from edge.pipeline import Filtro, Pipeline

T = datetime(2026, 12, 2, tzinfo=timezone.utc)


def carga(seq: int, s1: float = 35.0, s2: float = 36.0, boot: int = 7) -> bytes:
    return json.dumps({"sensor1": s1, "sensor2": s2, "seq": seq, "boot_id": boot}).encode()


# ------------------------------------------------------------------ filtro


def test_filtro_descarta_por_motivo():
    filtro = Filtro()
    assert filtro.aplicar("n1", carga(1), T) is not None
    assert filtro.aplicar("n1", b"no-json", T) is None
    assert filtro.aplicar("n1", json.dumps({"sensor1": 30}).encode(), T) is None  # sin seq
    assert filtro.aplicar("n1", carga(1), T) is None  # mismo event_id
    assert filtro.aplicar("n1", carga(2, s1=90.0), T) is None  # fuera de [-10, 85]
    assert filtro.aplicar("n1", carga(3, s1=42.0), T) is None  # salto de 7 C
    assert filtro.descartes == {"invalido": 2, "duplicado": 1, "rango": 1, "salto": 1}


def test_filtro_mismo_seq_otro_arranque_no_es_duplicado():
    filtro = Filtro()
    assert filtro.aplicar("n1", carga(1, boot=1), T) is not None
    assert filtro.aplicar("n1", carga(1, boot=2), T) is not None


def test_filtro_acepta_nuevo_nivel_tras_saltos_seguidos():
    filtro = Filtro()
    filtro.aplicar("n1", carga(1, s1=30.0), T)
    resultados = [filtro.aplicar("n1", carga(s, s1=40.0), T) for s in (2, 3, 4)]
    assert resultados[:2] == [None, None] and resultados[2] is not None


def test_filtro_lru_acotado():
    filtro = Filtro(capacidad_lru=3)
    for seq in range(5):
        filtro.aplicar("n1", carga(seq), T)
    # El seq 0 ya salio de la LRU: vuelve a pasar (limite documentado).
    assert filtro.aplicar("n1", carga(0), T) is not None
    assert filtro.aplicar("n1", carga(4), T) is None


def test_lectura_del_buffer_del_nodo_conserva_su_hora():
    datos = json.loads(carga(1)) | {"retraso_ms": 90_000}
    aceptada = Filtro().aplicar("n1", json.dumps(datos).encode(), T)
    assert aceptada.recibido == T - timedelta(seconds=90)


# ------------------------------------------------------------ digital twin


def _edge(monkeypatch) -> tuple[servicio.Edge, list[dict]]:
    monkeypatch.setattr(servicio, "AJUSTES", replace(servicio.AJUSTES, edge_buffer_ruta=":memory:"))
    edge, comandos = servicio.Edge(), []
    monkeypatch.setattr(edge, "_publicar_cmd", lambda _nodo, cmd: comandos.append(cmd))
    return edge, comandos


def reportado(version: int, boot: int, relay: bool, cmd: str | None = None) -> bytes:
    return json.dumps(
        {"relay": relay, "version": version, "cmd_id": cmd, "seq": 0, "boot_id": boot}
    ).encode()


def test_nodo_reiniciado_recibe_otra_vez_su_desired(monkeypatch):
    edge, comandos = _edge(monkeypatch)
    edge._reportado("n1", reportado(0, boot=1, relay=False))
    edge._desired("n1", b'{"cmd_id": "c1", "relay": true, "version": 1}')
    edge._reportado("n1", reportado(1, boot=1, relay=True, cmd="c1"))
    assert len(comandos) == 1 and not edge._pendientes  # convergido

    edge._reportado("n1", reportado(0, boot=2, relay=False))  # arranque nuevo
    assert len(comandos) == 2 and comandos[1]["version"] == 1 and comandos[1]["relay"]
    # Los dos reportados iniciales son hechos distintos: el backend ve ambos.
    assert edge.buffer.pendientes == 3


def test_reportado_vigente_no_reenvia(monkeypatch):
    edge, comandos = _edge(monkeypatch)
    edge._desired("n1", b'{"cmd_id": "c1", "relay": false, "version": 1}')
    edge._reportado("n1", reportado(1, boot=1, relay=False, cmd="c1"))
    edge._reportado("n1", reportado(1, boot=1, relay=True, cmd="c1"))  # DIVERGED: no se pisa (ADR-003)
    assert len(comandos) == 1


# ----------------------------------------------------------------- ventana


def test_ventana_deslizante_acotada():
    ventana = Ventana(3)
    for valor in (10, 20, 30, 40):
        media = ventana.agregar(valor, valor * 2)
    assert len(ventana) == 3
    assert media == (30.0, 60.0)


# ------------------------------------------------------------- agregacion


def test_agregado_cada_n_lecturas_en_modo_agregado():
    pipeline = Pipeline(ventana=3, umbral=99, lecturas_regla=3)
    eventos = []
    for seq, s1 in enumerate([34.0, 35.0, 36.0, 37.0], start=1):
        eventos += pipeline.procesar("n1", carga(seq, s1=s1), T).eventos
    assert len(eventos) == 1
    agg = eventos[0]
    assert agg["tipo"] == "agregado"
    assert agg["event_id"] == "n1:7:agg:1-3"
    assert agg["n"] == 3 and (agg["seq_desde"], agg["seq_hasta"]) == (1, 3)
    assert agg["sensor1"] == {"media": 35.0, "min": 34.0, "max": 36.0}


def test_modo_crudo_un_evento_por_lectura():
    pipeline = Pipeline(ventana=3, umbral=99, lecturas_regla=3)
    eventos = []
    for seq in range(1, 5):
        eventos += pipeline.procesar("n1", carga(seq), T, modo="crudo").eventos
    assert [e["tipo"] for e in eventos] == ["lectura"] * 4
    assert eventos[0]["event_id"] == "n1:7:1"


# ------------------------------------------------------------------- regla


def test_regla_dispara_una_vez_tras_n_lecturas_y_se_rearma():
    regla = ReglaUmbral(umbral=40.0, lecturas=3)
    assert [regla.evaluar("n1", 41, 30) for _ in range(5)] == [False, False, True, False, False]
    assert regla.evaluar("n1", 39, 30) is False  # baja: se rearma
    assert [regla.evaluar("n1", 30, 41) for _ in range(3)] == [False, False, True]


def test_pipeline_regla_solo_si_es_local():
    for local, esperado in ((True, True), (False, False)):
        pipeline = Pipeline(ventana=2, umbral=40.0, lecturas_regla=3)
        disparos = [
            pipeline.procesar("n1", carga(s, s1=41.0), T, regla_local=local).disparo
            for s in range(1, 5)
        ]
        assert any(disparos) is esperado


# ------------------------------------------------------------------ buffer


def test_buffer_store_and_forward(tmp_path):
    ruta = str(tmp_path / "b.sqlite3")
    buffer = Buffer(ruta, maximo=100)
    for i in range(5):
        assert buffer.guardar({"event_id": f"e{i}", "i": i})
    assert not buffer.guardar({"event_id": "e0"})  # idempotente tambien aqui
    assert [e["i"] for e in buffer.lote(3)] == [0, 1, 2]  # orden de llegada
    buffer.confirmar(["e0", "e1"])
    buffer.cerrar()

    # Sobrevive a un reinicio del proceso.
    buffer = Buffer(ruta, maximo=100)
    assert buffer.pendientes == 3
    assert buffer.lote(10)[0]["event_id"] == "e2"


def test_buffer_lleno_descarta_el_mas_antiguo():
    buffer = Buffer(":memory:", maximo=3)
    for i in range(5):
        buffer.guardar({"event_id": f"e{i}"})
    assert buffer.pendientes == 3
    assert buffer.descartados == 2
    assert [e["event_id"] for e in buffer.lote(10)] == ["e2", "e3", "e4"]
