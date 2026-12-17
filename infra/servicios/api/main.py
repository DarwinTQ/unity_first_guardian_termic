"""API REST: historial, Digital Twin y receptor del Edge.

La app Flutter la usa para cargar el historial al abrirse; el tiempo real
va por MQTT/WebSocket directo al broker. Solo hay dos escrituras:
  * POST /edge/eventos  -> lo que sube el Edge (con X-Edge-Token).
  * PUT /twins/{id}/desired -> la intencion del usuario (desired_state).

Documentacion interactiva: http://<host>:8001/docs
"""

from __future__ import annotations

import hmac
import json
import logging
import os
import statistics
import threading
from contextlib import asynccontextmanager
from datetime import timedelta
from pathlib import Path

import paho.mqtt.client as mqtt
from fastapi import Depends, FastAPI, Header, HTTPException, Query
from fastapi.middleware.cors import CORSMiddleware

from comun.ajustes import AJUSTES, TOPICO_DESIRED_NODO
from comun.almacen import Almacen, ahora_utc
from comun.modelos import (
    DesiredEntrante,
    LoteEdge,
    dispositivo_a_json,
    estadistica_a_json,
    historial_twin_a_json,
    lectura_a_json,
    twin_a_json,
)
from comun.stream import ReglaUmbral, Ventana

log = logging.getLogger("uvicorn.error")

_almacen: Almacen | None = None
_mqtt: mqtt.Client | None = None

# Regla evaluada en la nube (REGLA_EN=cloud, experimento B). Misma clase que
# usa el Edge: el experimento compara el lugar, no la regla.
_regla_cloud = ReglaUmbral(AJUSTES.edge_umbral, AJUSTES.edge_lecturas_regla)
_ventanas_cloud: dict[str, Ventana] = {}
_cerrojo_regla = threading.Lock()

RESULTADOS = Path(os.getenv("RESULTADOS_DIR", "/app/resultados"))


def obtener_almacen() -> Almacen:
    if _almacen is None:  # pragma: no cover - solo si se usa fuera del lifespan
        raise HTTPException(status_code=503, detail="Almacen no inicializado")
    return _almacen


@asynccontextmanager
async def ciclo_vida(_app: FastAPI):
    global _almacen, _mqtt
    _almacen = Almacen()
    _almacen.asegurar_indices()
    # Publica el desired retenido; el Edge lo traduce a comando.
    _mqtt = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id="tg-api")
    if AJUSTES.mqtt_usuario:
        _mqtt.username_pw_set(AJUSTES.mqtt_usuario, AJUSTES.mqtt_clave)
    _mqtt.connect_async(AJUSTES.mqtt_host, AJUSTES.mqtt_port, keepalive=30)
    _mqtt.loop_start()
    yield
    _mqtt.loop_stop()
    _mqtt.disconnect()
    _almacen.cerrar()
    _almacen = None


app = FastAPI(
    title="TermicGuard API",
    description="Historial de temperaturas de los nodos ESP32",
    version="2.0.0",
    lifespan=ciclo_vida,
)

# La app web se sirve desde otro origen (o desde file://), asi que CORS abierto.
# Perfil de LAN local; restringir si se publica fuera.
app.add_middleware(
    CORSMiddleware,
    allow_origins=["*"],
    allow_methods=["GET", "PUT", "POST"],
    allow_headers=["*"],
)


@app.get("/", summary="Estado del servicio")
def estado(almacen: Almacen = Depends(obtener_almacen)) -> dict:
    conectado = almacen.ping()
    return {
        "estado": "ok" if conectado else "degradado",
        "mongodb": "conectado" if conectado else "sin conexion",
    }


@app.get("/lecturas", summary="Historial de lecturas (mas reciente primero)")
def listar_lecturas(
    limite: int = Query(50, ge=1, le=1000),
    dispositivo: str | None = Query(None, description="Filtra por un nodo concreto"),
    desplazamiento: int = Query(0, ge=0, description="Saltar N lecturas (paginacion)"),
    almacen: Almacen = Depends(obtener_almacen),
) -> list[dict]:
    return [
        lectura_a_json(d)
        for d in almacen.historial(limite, dispositivo, desplazamiento)
    ]


@app.get("/lecturas/total", summary="Numero de lecturas almacenadas")
def total_lecturas(
    dispositivo: str | None = Query(None),
    almacen: Almacen = Depends(obtener_almacen),
) -> dict:
    return {"total": almacen.contar_lecturas(dispositivo)}


@app.get("/lecturas/ultima", summary="Ultima lectura registrada")
def ultima_lectura(
    dispositivo: str | None = Query(None),
    almacen: Almacen = Depends(obtener_almacen),
) -> dict:
    doc = almacen.ultima(dispositivo)
    if doc is None:
        raise HTTPException(status_code=404, detail="Aun no hay lecturas")
    return lectura_a_json(doc)


@app.get("/dispositivos", summary="Nodos conocidos y su estado")
def listar_dispositivos(almacen: Almacen = Depends(obtener_almacen)) -> list[dict]:
    return [dispositivo_a_json(d) for d in almacen.listar_dispositivos()]


@app.get("/estadisticas", summary="Agregados por nodo sobre la serie completa")
def listar_estadisticas(
    horas: int | None = Query(
        None,
        ge=1,
        le=8760,
        description="Limita el calculo a las ultimas N horas; sin valor, todo el historico",
    ),
    almacen: Almacen = Depends(obtener_almacen),
) -> list[dict]:
    desde = ahora_utc() - timedelta(hours=horas) if horas else None
    return [estadistica_a_json(d) for d in almacen.estadisticas(desde)]


@app.get("/bd/resumen", summary="Colecciones, indices y tamaño de la base")
def resumen_bd(almacen: Almacen = Depends(obtener_almacen)) -> dict:
    return almacen.resumen_bd()


# ------------------------------------------------------------------ Edge


def verificar_token(x_edge_token: str = Header("")) -> None:
    if not hmac.compare_digest(x_edge_token, AJUSTES.edge_token):
        raise HTTPException(status_code=401, detail="X-Edge-Token invalido")


@app.post(
    "/edge/eventos",
    summary="Lote de eventos del Edge (idempotente por event_id)",
    dependencies=[Depends(verificar_token)],
)
def recibir_eventos(lote: LoteEdge, almacen: Almacen = Depends(obtener_almacen)) -> dict:
    if lote.estado_edge:
        almacen.guardar_estado_edge(lote.estado_edge)
    resultado = almacen.guardar_eventos([e.model_dump() for e in lote.eventos])
    for evento in resultado.pop("nuevos"):
        if evento["tipo"] == "lectura" and evento.get("evaluar_regla"):
            _evaluar_regla_cloud(almacen, evento)
    return resultado


def _evaluar_regla_cloud(almacen: Almacen, evento: dict) -> None:
    nodo = evento["nodo"]
    with _cerrojo_regla:
        ventana = _ventanas_cloud.setdefault(nodo, Ventana(AJUSTES.edge_ventana))
        media1, media2 = ventana.agregar(evento["sensor1"], evento["sensor2"])
        disparo = _regla_cloud.evaluar(nodo, media1, media2)
    if disparo:
        log.warning("[%s] regla cloud: media %.1f/%.1f -> desired relay ON", nodo, media1, media2)
        _publicar_desired(almacen, nodo, True, "regla-cloud", evento.get("seq"))


def _publicar_desired(
    almacen: Almacen, nodo: str, relay: bool, por: str, seq_disparo: int | None = None
) -> dict:
    twin, mensaje = almacen.cambiar_desired(nodo, relay, por, seq_disparo)
    if _mqtt is not None:
        _mqtt.publish(TOPICO_DESIRED_NODO.format(nodo=nodo), json.dumps(mensaje), qos=1, retain=True)
    return twin


@app.get("/metricas/edge", summary="Ultimo estado reportado por cada Edge")
def metricas_edge(almacen: Almacen = Depends(obtener_almacen)) -> list[dict]:
    return [
        {k: (v.isoformat() if hasattr(v, "isoformat") else v) for k, v in d.items()}
        for d in almacen.listar_estado_edge()
    ]


@app.get("/eventos/duplicados", summary="count(event_id) vs distinct (exp. E)")
def duplicados(almacen: Almacen = Depends(obtener_almacen)) -> dict:
    return almacen.conteo_duplicados()


# ----------------------------------------------------------- Digital Twin


@app.get("/twins", summary="Digital Twin de cada nodo")
def listar_twins(almacen: Almacen = Depends(obtener_almacen)) -> list[dict]:
    return [twin_a_json(t) for t in almacen.listar_twins()]


@app.get("/twins/{nodo}", summary="Digital Twin de un nodo")
def obtener_twin(nodo: str, almacen: Almacen = Depends(obtener_almacen)) -> dict:
    twin = almacen.obtener_twin(nodo)
    if twin is None:
        raise HTTPException(status_code=404, detail="Twin desconocido")
    return twin_a_json(twin)


@app.put("/twins/{nodo}/desired", summary="Cambia el desired_state (intencion)")
def cambiar_desired(
    nodo: str, cuerpo: DesiredEntrante, almacen: Almacen = Depends(obtener_almacen)
) -> dict:
    return twin_a_json(_publicar_desired(almacen, nodo, cuerpo.relay, "usuario"))


@app.get("/twins/{nodo}/historial", summary="Comandos del twin con su T_conv")
def historial_twin(
    nodo: str,
    limite: int = Query(50, ge=1, le=500),
    almacen: Almacen = Depends(obtener_almacen),
) -> list[dict]:
    return [historial_twin_a_json(d) for d in almacen.historial_twin(nodo, limite)]


@app.get("/metricas/twin", summary="Estadisticos de T_conv (ms)")
def metricas_twin(almacen: Almacen = Depends(obtener_almacen)) -> dict:
    tiempos = sorted(almacen.tiempos_convergencia())
    if not tiempos:
        return {"n": 0, "media": None, "p50": None, "p95": None, "max": None}
    return {
        "n": len(tiempos),
        "media": round(statistics.fmean(tiempos), 1),
        "p50": round(statistics.median(tiempos), 1),
        "p95": tiempos[min(len(tiempos) - 1, round(0.95 * (len(tiempos) - 1)))],
        "max": tiempos[-1],
    }


# ------------------------------------------------------------ Experimentos


@app.get("/experimentos", summary="Ultimo resumen de infra/resultados/")
def experimentos() -> dict:
    """Sirve el resumen.json mas reciente que dejo herramientas/experimentos.py."""
    carpetas = sorted(p for p in RESULTADOS.glob("*/resumen.json"))
    if not carpetas:
        raise HTTPException(status_code=404, detail="Aun no se han ejecutado experimentos")
    return json.loads(carpetas[-1].read_text(encoding="utf-8"))
