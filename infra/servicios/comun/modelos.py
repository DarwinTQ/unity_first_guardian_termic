"""Contrato de datos compartido entre el ESP32, Mongo y la app Flutter.

`LecturaEntrante` valida lo que llega por MQTT; `a_json` define la forma
exacta que consume la app. Cambiar un nombre aqui obliga a cambiarlo en
`lib/modelos/` del cliente Flutter.
"""

from __future__ import annotations

from datetime import datetime
from typing import Any, Literal

from pydantic import BaseModel, ConfigDict, Field

# Margen generoso: filtra basura (NaN, sensor desconectado) sin asumir el
# rango exacto del firmware.
TEMP_MINIMA_VALIDA = -50.0
TEMP_MAXIMA_VALIDA = 150.0


class LecturaEntrante(BaseModel):
    """Payload JSON publicado por un nodo ESP32."""

    dispositivo: str = Field(min_length=1, max_length=64)
    sensor1: float = Field(ge=TEMP_MINIMA_VALIDA, le=TEMP_MAXIMA_VALIDA)
    sensor2: float = Field(ge=TEMP_MINIMA_VALIDA, le=TEMP_MAXIMA_VALIDA)
    rssi: int | None = None
    uptime_ms: int | None = None
    # Laboratorio 3. `seq` + `boot_id` forman el event_id que el Edge usa
    # para descartar duplicados; sin ellos no hay idempotencia posible.
    seq: int = Field(ge=0)
    boot_id: int = Field(ge=0)
    relay: bool = False
    # Tiempo que la lectura paso en el buffer del nodo. No es una hora (el ESP32
    # no tiene reloj): el Edge lo resta a su propia marca de llegada.
    retraso_ms: int = Field(0, ge=0, le=86_400_000)


class ReportadoEntrante(BaseModel):
    """Estado que el nodo publica (retenido) tras aplicar un comando o su
    regla local de seguridad."""

    relay: bool
    version: int = Field(ge=0)
    cmd_id: str | None = None
    seq: int = Field(ge=0)
    temp1: float | None = None
    temp2: float | None = None
    origen: str = "twin"  # "twin" | "edge" | "cloud" | "local"
    # Distingue el primer reportado de dos arranques; None = firmware antiguo.
    boot_id: int | None = Field(None, ge=0)


class DesiredEntrante(BaseModel):
    """Cuerpo de PUT /twins/{id}/desired: la intencion del usuario."""

    relay: bool


class EventoEdge(BaseModel):
    """Envoltorio comun de lo que sube el Edge; el resto de campos depende
    del tipo y lo interpreta `Almacen._aplicar_evento`."""

    model_config = ConfigDict(extra="allow")

    tipo: Literal["lectura", "agregado", "alarma", "reportado", "estado"]
    event_id: str = Field(min_length=1, max_length=200)
    nodo: str = Field(min_length=1, max_length=64)


class LoteEdge(BaseModel):
    """Cuerpo de POST /edge/eventos."""

    estado_edge: dict[str, Any] | None = None
    eventos: list[EventoEdge] = Field(max_length=1000)


def lectura_a_json(doc: dict[str, Any]) -> dict[str, Any]:
    """Documento de Mongo -> JSON de la API."""
    return {
        "id": str(doc["_id"]),
        "dispositivo": doc.get("dispositivo", ""),
        "sensor1": doc["sensor1"],
        "sensor2": doc["sensor2"],
        "fecha": _iso(doc["fecha"]),
        "rssi": doc.get("rssi"),
        "seq": doc.get("seq"),
        "relay": doc.get("relay"),
        # >1 = punto agregado por el Edge (media de N lecturas).
        "n": doc.get("n", 1),
    }


def twin_a_json(doc: dict[str, Any]) -> dict[str, Any]:
    """Documento de `twins` -> JSON de la API (fechas en ISO)."""
    return {
        "twin_id": doc["_id"],
        "reported_state": _fechas_iso(doc.get("reported_state")),
        "desired_state": _fechas_iso(doc.get("desired_state")),
        "sync_status": doc.get("sync_status", "PENDING"),
        "ultimo_comando": _fechas_iso(doc.get("ultimo_comando")),
    }


def historial_twin_a_json(doc: dict[str, Any]) -> dict[str, Any]:
    datos = _fechas_iso(doc)
    datos.pop("_id", None)
    return datos


def _fechas_iso(datos: dict[str, Any] | None) -> dict[str, Any] | None:
    if datos is None:
        return None
    return {k: _iso(v) if isinstance(v, datetime) else v for k, v in datos.items()}


def dispositivo_a_json(doc: dict[str, Any]) -> dict[str, Any]:
    """Documento de la coleccion `dispositivos` -> JSON de la API."""
    return {
        "dispositivo": doc["_id"],
        "estado": doc.get("estado", "desconocido"),
        "vista_por_ultima_vez": _iso(doc.get("vista_por_ultima_vez")),
        "ultima_lectura": (
            {
                "sensor1": doc["ultima_lectura"]["sensor1"],
                "sensor2": doc["ultima_lectura"]["sensor2"],
                "fecha": _iso(doc["ultima_lectura"]["fecha"]),
            }
            if doc.get("ultima_lectura")
            else None
        ),
    }


def estadistica_a_json(doc: dict[str, Any]) -> dict[str, Any]:
    """Resultado del `$group` de `Almacen.estadisticas` -> JSON de la API.

    `intervalo_medio_s` es el periodo real de publicacion del nodo medido
    sobre lo persistido: con N lecturas hay N-1 huecos entre la primera y
    la ultima. Permite comparar el ritmo real con el nominal del firmware
    sin que la app tenga que recalcularlo.
    """
    lecturas = doc.get("lecturas", 0)
    primera = doc.get("primera")
    ultima = doc.get("ultima")

    intervalo = None
    if lecturas > 1 and isinstance(primera, datetime) and isinstance(ultima, datetime):
        intervalo = (ultima - primera).total_seconds() / (lecturas - 1)

    return {
        "dispositivo": doc["_id"],
        "lecturas": lecturas,
        "sensor1": _resumen_sensor(doc, "sensor1"),
        "sensor2": _resumen_sensor(doc, "sensor2"),
        "rssi_prom": _redondear(doc.get("rssi_prom"), 1),
        "primera": _iso(primera),
        "ultima": _iso(ultima),
        "intervalo_medio_s": _redondear(intervalo, 2),
    }


def _resumen_sensor(doc: dict[str, Any], sensor: str) -> dict[str, Any]:
    return {
        "minimo": _redondear(doc.get(f"{sensor}_min"), 1),
        "maximo": _redondear(doc.get(f"{sensor}_max"), 1),
        "promedio": _redondear(doc.get(f"{sensor}_prom"), 2),
    }


def _redondear(valor: float | None, decimales: int) -> float | None:
    return round(valor, decimales) if isinstance(valor, (int, float)) else None


def _iso(valor: datetime | None) -> str | None:
    return valor.isoformat() if isinstance(valor, datetime) else None
