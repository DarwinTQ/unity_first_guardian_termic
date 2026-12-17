"""Pipeline de flujo del Edge: Stream -> Filtro -> Ventana -> Agregacion ->
Regla -> Evento.

Todo aqui es puro (sin red ni disco): recibe bytes y devuelve eventos. El
servicio (`__main__`) decide que hacer con ellos. Asi se prueba con pytest
sin broker ni API.
"""

from __future__ import annotations

import json
from collections import Counter, OrderedDict
from dataclasses import dataclass, field
from datetime import datetime, timedelta
from typing import Any

from pydantic import ValidationError

from comun.modelos import LecturaEntrante
from comun.stream import ReglaUmbral, Ventana

TEMP_MIN_EDGE = -10.0
TEMP_MAX_EDGE = 85.0
# Un sensor termico no sube 5 C en un periodo de 5 s: eso es ruido electrico.
SALTO_MAX = 5.0
# Tras tantos "saltos" seguidos el nuevo nivel es real (sensor recolocado).
SALTOS_PARA_ACEPTAR = 3


def event_id_lectura(nodo: str, boot_id: int, seq: int) -> str:
    return f"{nodo}:{boot_id}:{seq}"


@dataclass(slots=True)
class LecturaEdge:
    nodo: str
    lectura: LecturaEntrante
    recibido: datetime
    bytes: int

    @property
    def event_id(self) -> str:
        return event_id_lectura(self.nodo, self.lectura.boot_id, self.lectura.seq)


class Filtro:
    """Descarta lo invalido, lo fisicamente imposible y lo repetido.

    Cuenta cada descarte por motivo: es lo que la vista Edge enseña como
    "duplicados filtrados" y lo que mide el experimento E.
    """

    def __init__(self, capacidad_lru: int = 5000) -> None:
        self.descartes: Counter[str] = Counter()
        self._vistos: OrderedDict[str, None] = OrderedDict()
        self._capacidad = capacidad_lru
        self._ultima: dict[str, tuple[float, float]] = {}
        self._saltos: dict[str, int] = {}

    def aplicar(self, nodo: str, payload: bytes, recibido: datetime) -> LecturaEdge | None:
        try:
            crudo = json.loads(payload)
            if not isinstance(crudo, dict):
                raise ValueError("no es un objeto")
            crudo["dispositivo"] = nodo  # el topico manda sobre el payload
            lectura = LecturaEntrante.model_validate(crudo)
        except (ValueError, ValidationError):
            self.descartes["invalido"] += 1
            return None

        medida = recibido - timedelta(milliseconds=lectura.retraso_ms)
        candidata = LecturaEdge(nodo, lectura, medida, len(payload))
        if self._ya_visto(candidata.event_id):
            self.descartes["duplicado"] += 1
            return None

        s1, s2 = lectura.sensor1, lectura.sensor2
        if not all(TEMP_MIN_EDGE <= t <= TEMP_MAX_EDGE for t in (s1, s2)):
            self.descartes["rango"] += 1
            return None

        anterior = self._ultima.get(nodo)
        if anterior and max(abs(s1 - anterior[0]), abs(s2 - anterior[1])) > SALTO_MAX:
            self._saltos[nodo] = self._saltos.get(nodo, 0) + 1
            if self._saltos[nodo] < SALTOS_PARA_ACEPTAR:
                self.descartes["salto"] += 1
                return None
        self._saltos[nodo] = 0
        self._ultima[nodo] = (s1, s2)
        return candidata

    def _ya_visto(self, event_id: str) -> bool:
        if event_id in self._vistos:
            self._vistos.move_to_end(event_id)
            return True
        self._vistos[event_id] = None
        if len(self._vistos) > self._capacidad:
            self._vistos.popitem(last=False)
        return False


@dataclass(slots=True)
class Resultado:
    """Lo que sale del pipeline por cada lectura aceptada."""

    lectura: LecturaEdge
    media1: float
    media2: float
    n: int  # lecturas en la ventana deslizante
    eventos: list[dict[str, Any]] = field(default_factory=list)
    disparo: bool = False


class Pipeline:
    """Estado por nodo: ventana deslizante + lote tumbling + regla."""

    def __init__(self, ventana: int, umbral: float, lecturas_regla: int) -> None:
        self.tamano = ventana
        self.filtro = Filtro()
        self.regla = ReglaUmbral(umbral, lecturas_regla)
        self._ventanas: dict[str, Ventana] = {}
        self._lotes: dict[str, list[LecturaEdge]] = {}

    def procesar(
        self,
        nodo: str,
        payload: bytes,
        recibido: datetime,
        modo: str = "agregado",
        regla_local: bool = True,
    ) -> Resultado | None:
        lectura = self.filtro.aplicar(nodo, payload, recibido)
        if lectura is None:
            return None

        ventana = self._ventanas.setdefault(nodo, Ventana(self.tamano))
        media1, media2 = ventana.agregar(lectura.lectura.sensor1, lectura.lectura.sensor2)
        resultado = Resultado(lectura, media1, media2, len(ventana))

        lote = self._lotes.setdefault(nodo, [])
        if modo == "crudo":
            lote.clear()  # en crudo no se agrega: se evitaria doble escritura
            resultado.eventos.append(evento_lectura(lectura, evaluar_regla=not regla_local))
        else:
            lote.append(lectura)
            if len(lote) >= self.tamano:
                resultado.eventos.append(evento_agregado(lote))
                lote.clear()

        if regla_local and self.regla.evaluar(nodo, media1, media2):
            resultado.disparo = True
        return resultado


def evento_lectura(lectura: LecturaEdge, evaluar_regla: bool = False) -> dict[str, Any]:
    datos = lectura.lectura
    return {
        "tipo": "lectura",
        "event_id": lectura.event_id,
        "nodo": lectura.nodo,
        "sensor1": datos.sensor1,
        "sensor2": datos.sensor2,
        "rssi": datos.rssi,
        "seq": datos.seq,
        "boot_id": datos.boot_id,
        "relay": datos.relay,
        "recibido": lectura.recibido.isoformat(),
        "evaluar_regla": evaluar_regla,
    }


def evento_agregado(lote: list[LecturaEdge]) -> dict[str, Any]:
    primera, ultima = lote[0], lote[-1]

    def resumen(valores: list[float]) -> dict[str, float]:
        return {
            "media": round(sum(valores) / len(valores), 2),
            "min": min(valores),
            "max": max(valores),
        }

    return {
        "tipo": "agregado",
        "event_id": (
            f"{ultima.nodo}:{ultima.lectura.boot_id}:agg:"
            f"{primera.lectura.seq}-{ultima.lectura.seq}"
        ),
        "nodo": ultima.nodo,
        "ventana_inicio": primera.recibido.isoformat(),
        "ventana_fin": ultima.recibido.isoformat(),
        "n": len(lote),
        "sensor1": resumen([l.lectura.sensor1 for l in lote]),
        "sensor2": resumen([l.lectura.sensor2 for l in lote]),
        "seq_desde": primera.lectura.seq,
        "seq_hasta": ultima.lectura.seq,
        "relay": ultima.lectura.relay,
    }
