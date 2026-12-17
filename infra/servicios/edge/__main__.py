"""Nodo Edge: unico consumidor de la telemetria cruda.

    DEVICE --MQTT--> EDGE --eventos/agregados (HTTP, "WAN")--> BACKEND/TWIN
    BACKEND --twin/<id>/desired--> EDGE --cmd/<id>--> DEVICE --reportado--> EDGE

Reemplaza al antiguo servicio `ingesta`: ya no escribe en Mongo, procesa en
local y sube eventos por un buffer persistente. Si el backend cae, el
pipeline, la regla local y los comandos siguen funcionando.

Control en caliente por MQTT (termic_guard/edge/control), JSON con
cualquiera de: {"modo": "crudo"|"agregado", "wan_caida": bool,
"regla_en": "edge"|"cloud", "latencia_wan_ms": int}.
"""

from __future__ import annotations

import json
import logging
import signal
import sys
import threading
import time
from dataclasses import dataclass
from datetime import datetime, timezone
from types import FrameType
from typing import Any

import paho.mqtt.client as mqtt
from pydantic import ValidationError

from comun.ajustes import (
    AJUSTES,
    TOPICO_CMD,
    TOPICO_DESIRED,
    TOPICO_EDGE_AGREGADO,
    TOPICO_EDGE_CONTROL,
    TOPICO_EDGE_ESTADO,
    TOPICO_ESTADO,
    TOPICO_REPORTADO,
    TOPICO_TELEMETRIA,
)
from comun.modelos import ReportadoEntrante

from .buffer import Buffer
from .enlace import EnlaceWan
from .pipeline import Pipeline

ID_CLIENTE = "tg-edge"
ESTADO_CADA = 2.0
CMD_REINTENTO_CADA = 2.0

logging.basicConfig(
    level=logging.INFO,
    format="%(asctime)s %(levelname)-7s %(name)s %(message)s",
    datefmt="%H:%M:%S",
)
log = logging.getLogger("edge")


def ahora() -> datetime:
    return datetime.now(timezone.utc)


def nodo_desde_topico(topico: str, posicion: int = 2) -> str | None:
    """`termic_guard/telemetria/esp32-01` -> `esp32-01`."""
    partes = topico.split("/")
    return partes[posicion] if len(partes) > posicion and partes[posicion] else None


@dataclass(slots=True)
class ComandoPendiente:
    """Desired aun no confirmado por un reportado con su version."""

    mensaje: dict[str, Any]
    enviado: float = 0.0
    intentos: int = 0


class Edge:
    def __init__(self) -> None:
        self.modo = AJUSTES.edge_modo
        self.regla_en = AJUSTES.edge_regla_en
        self.pipeline = Pipeline(
            AJUSTES.edge_ventana, AJUSTES.edge_umbral, AJUSTES.edge_lecturas_regla
        )
        self.buffer = Buffer(AJUSTES.edge_buffer_ruta, AJUSTES.edge_buffer_max)
        self.enlace = EnlaceWan(
            AJUSTES.edge_api_url,
            AJUSTES.edge_token,
            self.buffer,
            AJUSTES.edge_lote,
            self.estado,
        )
        self.enlace.caida_simulada = AJUSTES.edge_wan_caida
        self.enlace.latencia_ms = AJUSTES.edge_latencia_wan_ms

        self.mensajes_crudos = 0
        self.bytes_crudos = 0
        self.eventos_generados = 0
        self.alarmas = 0

        self._cerrojo = threading.Lock()
        self._pendientes: dict[str, ComandoPendiente] = {}
        self._version_reportada: dict[str, int] = {}
        self._deseado: dict[str, dict[str, Any]] = {}  # ultimo desired de cada nodo
        self._en_linea: set[str] = set()
        self._parar = threading.Event()

        self._mqtt = mqtt.Client(
            mqtt.CallbackAPIVersion.VERSION2,
            client_id=ID_CLIENTE,
            clean_session=False,  # el broker nos guarda los QoS 1 si caemos
        )
        if AJUSTES.mqtt_usuario:
            self._mqtt.username_pw_set(AJUSTES.mqtt_usuario, AJUSTES.mqtt_clave)
        self._mqtt.reconnect_delay_set(min_delay=1, max_delay=4)  # LAN: sin Edge no hay comandos
        self._mqtt.on_connect = self._al_conectar
        self._mqtt.on_message = self._al_recibir

    # --------------------------------------------------------------- estado

    def estado(self) -> dict[str, Any]:
        enviados = self.enlace.bytes_enviados
        return {
            "edge_id": AJUSTES.edge_id,
            "backend_ok": self.enlace.backend_ok,
            "buffer_pendientes": self.buffer.pendientes,
            "buffer_descartados": self.buffer.descartados,
            "enviados": self.enlace.eventos_enviados,
            "mensajes_enviados": self.enlace.mensajes_enviados,
            "bytes_enviados": enviados,
            "mensajes_crudos": self.mensajes_crudos,
            "bytes_crudos": self.bytes_crudos,
            # 1 - B_edge/B_raw: fraccion de trafico WAN que el Edge se ahorra.
            "r_trafico": round(1 - enviados / self.bytes_crudos, 4) if self.bytes_crudos else None,
            "duplicados_filtrados": self.pipeline.filtro.descartes["duplicado"],
            "descartes": dict(self.pipeline.filtro.descartes),
            "eventos_generados": self.eventos_generados,
            "alarmas": self.alarmas,
            "cmd_pendientes": len(self._pendientes),
            "modo": self.modo,
            "regla_en": self.regla_en,
            "wan_caida_simulada": self.enlace.caida_simulada,
            "latencia_wan_ms": self.enlace.latencia_ms,
            "ts": ahora().isoformat(),
        }

    # ------------------------------------------------------------- callbacks

    def _al_conectar(self, cliente, _datos, _flags, codigo, _props=None) -> None:
        if codigo != 0:
            log.error("Conexion MQTT rechazada: %s", codigo)
            return
        log.info("Conectado a MQTT %s:%d", AJUSTES.mqtt_host, AJUSTES.mqtt_port)
        cliente.subscribe(
            [
                (TOPICO_TELEMETRIA, 1),
                (TOPICO_ESTADO, 1),
                (TOPICO_REPORTADO, 1),
                (TOPICO_DESIRED, 1),
                (TOPICO_EDGE_CONTROL, 1),
            ]
        )

    def _al_recibir(self, _cliente, _datos, mensaje: mqtt.MQTTMessage) -> None:
        topico = mensaje.topic
        try:
            if "/telemetria/" in topico:
                self._telemetria(nodo_desde_topico(topico), mensaje.payload)
            elif "/reportado/" in topico:
                self._reportado(nodo_desde_topico(topico), mensaje.payload)
            elif topico.endswith("/desired"):
                self._desired(nodo_desde_topico(topico), mensaje.payload)
            elif "/estado/" in topico:
                self._estado_nodo(nodo_desde_topico(topico), mensaje.payload)
            elif topico == TOPICO_EDGE_CONTROL:
                self._control(mensaje.payload)
        except Exception:
            # Un payload corrupto no debe matar el bucle del Edge.
            log.exception("Error procesando %s", topico)

    # ------------------------------------------------------------- pipeline

    def _telemetria(self, nodo: str | None, payload: bytes) -> None:
        if nodo is None:
            return
        self.mensajes_crudos += 1
        self.bytes_crudos += len(payload)
        recibido = ahora()
        regla_local = self.regla_en == "edge"
        resultado = self.pipeline.procesar(nodo, payload, recibido, self.modo, regla_local)
        if resultado is None:
            return

        # Media movil para la app (LAN): no cuenta como trafico WAN.
        lectura = resultado.lectura.lectura
        self._mqtt.publish(
            TOPICO_EDGE_AGREGADO.format(nodo=nodo),
            json.dumps(
                {
                    "seq": lectura.seq,
                    "media1": round(resultado.media1, 2),
                    "media2": round(resultado.media2, 2),
                    "n": resultado.n,
                }
            ),
        )

        if resultado.disparo:
            self._regla_disparada(nodo, resultado, recibido)
        for evento in resultado.eventos:
            self._encolar(evento)

    def _regla_disparada(self, nodo: str, resultado, detectado: datetime) -> None:
        """Respuesta local: el Edge ordena encender sin pasar por la nube."""
        seq = resultado.lectura.lectura.seq
        comando = {
            "cmd_id": f"edge-{nodo}-{resultado.lectura.lectura.boot_id}-{seq}",
            "relay": True,
            "version": int(self._deseado.get(nodo, {}).get("version", 0)),
            "origen": "edge",
            "seq_disparo": seq,
        }
        self._publicar_cmd(nodo, comando)
        comandado = ahora()
        self.alarmas += 1
        log.warning(
            "[%s] ALARMA media movil %.1f/%.1f C > %.1f -> relay ON (%.1f ms)",
            nodo, resultado.media1, resultado.media2, AJUSTES.edge_umbral,
            (comandado - detectado).total_seconds() * 1000,
        )
        self._encolar(
            {
                "tipo": "alarma",
                "event_id": f"{resultado.lectura.event_id}:alarma",
                "nodo": nodo,
                "media1": round(resultado.media1, 2),
                "media2": round(resultado.media2, 2),
                "umbral": AJUSTES.edge_umbral,
                "seq_disparo": seq,
                "t_deteccion": detectado.isoformat(),
                "t_comando": comandado.isoformat(),
            }
        )

    def _encolar(self, evento: dict[str, Any]) -> None:
        if self.buffer.guardar(evento):
            self.eventos_generados += 1
            self.enlace.despertar()

    # ---------------------------------------------------------- digital twin

    def _desired(self, nodo: str | None, payload: bytes) -> None:
        """twin/<id>/desired (retenido) -> cmd/<id>, con reintentos."""
        if nodo is None or not payload:
            return
        mensaje = json.loads(payload)
        version = int(mensaje["version"])
        self._deseado[nodo] = {**mensaje, "origen": mensaje.get("origen", "twin")}
        if self._version_reportada.get(nodo, -1) >= version:
            return  # ya convergido (p. ej. retenido releido al reconectar)
        log.info("[%s] desired v%d relay=%s -> comando", nodo, version, mensaje["relay"])
        self._ordenar(nodo)

    def _ordenar(self, nodo: str) -> None:
        with self._cerrojo:
            self._pendientes[nodo] = ComandoPendiente(self._deseado[nodo])
        self._intentar(nodo, inmediato=True)

    def _intentar(self, nodo: str, inmediato: bool = False) -> None:
        with self._cerrojo:
            pendiente = self._pendientes.get(nodo)
            if pendiente is None:
                return
            pendiente.enviado = time.monotonic()
            pendiente.intentos += 1
            mensaje = pendiente.mensaje
        retraso = self.enlace.latencia_ms / 1000 if inmediato else 0
        if retraso:
            # El desired viene del backend: en la WAN emulada cruza la latencia de bajada.
            threading.Timer(retraso, self._publicar_cmd, (nodo, mensaje)).start()
        else:
            self._publicar_cmd(nodo, mensaje)

    def _publicar_cmd(self, nodo: str, comando: dict[str, Any]) -> None:
        self._mqtt.publish(TOPICO_CMD.format(nodo=nodo), json.dumps(comando), qos=1)

    def _reintentos(self) -> None:
        """Reenvia cada 2 s los comandos sin reportado; pausa si el nodo esta offline."""
        while not self._parar.wait(0.5):
            ahora_m = time.monotonic()
            with self._cerrojo:
                vencidos = [
                    nodo
                    for nodo, p in self._pendientes.items()
                    if nodo in self._en_linea
                    and p.intentos < AJUSTES.edge_cmd_reintentos
                    and ahora_m - p.enviado >= CMD_REINTENTO_CADA
                ]
            for nodo in vencidos:
                log.info("[%s] sin reportado: reintento de comando", nodo)
                self._intentar(nodo)

    def _reportado(self, nodo: str | None, payload: bytes) -> None:
        if nodo is None or not payload:
            return
        try:
            rep = ReportadoEntrante.model_validate_json(payload)
        except ValidationError:
            log.warning("[%s] reportado invalido: %r", nodo, payload[:120])
            return
        self._version_reportada[nodo] = rep.version
        with self._cerrojo:
            pendiente = self._pendientes.get(nodo)
            if pendiente and rep.version >= int(pendiente.mensaje["version"]):
                del self._pendientes[nodo]
        deseado = self._deseado.get(nodo)
        if pendiente is None and deseado and rep.version < int(deseado["version"]):
            # El nodo ya habia convergido y retrocede: reinicio y perdio su RAM.
            log.info("[%s] reportado v%d < desired v%s: reenvio", nodo, rep.version, deseado["version"])
            self._ordenar(nodo)
        self._encolar(
            {
                "tipo": "reportado",
                "event_id": f"{nodo}:rep:{rep.boot_id}:{rep.cmd_id}:{rep.seq}:{rep.relay}",
                "nodo": nodo,
                **rep.model_dump(),
                "recibido": ahora().isoformat(),
            }
        )

    def _estado_nodo(self, nodo: str | None, payload: bytes) -> None:
        if nodo is None:
            return
        estado = payload.decode("utf-8", errors="replace").strip().lower()
        if estado not in ("online", "offline"):
            return
        with self._cerrojo:
            if estado == "online":
                self._en_linea.add(nodo)
                pendiente = self._pendientes.get(nodo)
                if pendiente:
                    pendiente.intentos = 0  # reconciliacion al volver el nodo
                    pendiente.enviado = 0.0
            else:
                self._en_linea.discard(nodo)
        self._encolar(
            {
                "tipo": "estado",
                "event_id": f"{nodo}:estado:{estado}:{time.time_ns()}",
                "nodo": nodo,
                "estado": estado,
                "recibido": ahora().isoformat(),
            }
        )

    # --------------------------------------------------------------- control

    def _control(self, payload: bytes) -> None:
        orden = json.loads(payload)
        if orden.get("modo") in ("crudo", "agregado"):
            self.modo = orden["modo"]
        if orden.get("regla_en") in ("edge", "cloud"):
            self.regla_en = orden["regla_en"]
        if "wan_caida" in orden:
            self.enlace.caida_simulada = bool(orden["wan_caida"])
            self.enlace.reanudar()
        if "latencia_wan_ms" in orden:
            self.enlace.latencia_ms = max(0, int(orden["latencia_wan_ms"]))
        log.info(
            "Control: modo=%s regla_en=%s wan_caida=%s latencia=%d ms",
            self.modo, self.regla_en, self.enlace.caida_simulada, self.enlace.latencia_ms,
        )
        self._publicar_estado()

    def _publicar_estado(self) -> None:
        self._mqtt.publish(TOPICO_EDGE_ESTADO, json.dumps(self.estado()), qos=0, retain=True)

    def _bucle_estado(self) -> None:
        while not self._parar.wait(ESTADO_CADA):
            self._publicar_estado()

    # ----------------------------------------------------------------- ciclo

    def ejecutar(self) -> None:
        self.enlace.iniciar()
        threading.Thread(target=self._reintentos, daemon=True).start()
        threading.Thread(target=self._bucle_estado, daemon=True).start()
        log.info(
            "Edge %s: modo=%s regla_en=%s ventana=%d buffer=%d pendientes",
            AJUSTES.edge_id, self.modo, self.regla_en, AJUSTES.edge_ventana, self.buffer.pendientes,
        )
        self._mqtt.connect(AJUSTES.mqtt_host, AJUSTES.mqtt_port, keepalive=30)
        self._mqtt.loop_forever(retry_first_connection=True)

    def detener(self) -> None:
        self._parar.set()
        self.enlace.detener()
        self._mqtt.disconnect()


def main() -> int:
    edge = Edge()

    def apagar(_senal: int, _marco: FrameType | None) -> None:
        log.info("Apagando Edge...")
        edge.detener()

    signal.signal(signal.SIGINT, apagar)
    signal.signal(signal.SIGTERM, apagar)
    try:
        edge.ejecutar()
    finally:
        edge.buffer.cerrar()
    return 0


if __name__ == "__main__":
    sys.exit(main())
