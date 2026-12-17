"""Configuracion central de los servicios, leida del entorno.

Un unico sitio donde viven URIs, topicos y nombres de colecciones: los
servicios no vuelven a tocar os.getenv por su cuenta.
"""

from __future__ import annotations

import os
from dataclasses import dataclass

PREFIJO_TOPICO = "termic_guard"

# Comodin MQTT de un nivel: captura todos los nodos sin listarlos.
TOPICO_TELEMETRIA = f"{PREFIJO_TOPICO}/telemetria/+"
TOPICO_ESTADO = f"{PREFIJO_TOPICO}/estado/+"

# Laboratorio 3: control bidireccional y Edge.
TOPICO_CMD = f"{PREFIJO_TOPICO}/cmd/{{nodo}}"  # Edge -> nodo
TOPICO_REPORTADO = f"{PREFIJO_TOPICO}/reportado/+"  # nodo -> Edge (retenido)
TOPICO_DESIRED = f"{PREFIJO_TOPICO}/twin/+/desired"  # backend -> Edge (retenido)
TOPICO_DESIRED_NODO = f"{PREFIJO_TOPICO}/twin/{{nodo}}/desired"
TOPICO_EDGE_ESTADO = f"{PREFIJO_TOPICO}/edge/estado"  # Edge -> app (retenido)
TOPICO_EDGE_AGREGADO = f"{PREFIJO_TOPICO}/edge/agregado/{{nodo}}"  # Edge -> app
TOPICO_EDGE_CONTROL = f"{PREFIJO_TOPICO}/edge/control"  # app/experimentos -> Edge


@dataclass(frozen=True, slots=True)
class Ajustes:
    mongo_uri: str
    base_datos: str
    mqtt_host: str
    mqtt_port: int
    mqtt_usuario: str | None
    mqtt_clave: str | None
    # Secreto compartido Edge -> API. Perfil de desarrollo: cambiar fuera de la LAN.
    edge_token: str
    # Regla de umbral (media movil, C): la comparten Edge y backend (modo cloud).
    edge_umbral: float
    edge_lecturas_regla: int
    # Servicio Edge.
    edge_id: str
    edge_api_url: str
    edge_ventana: int
    edge_modo: str  # "agregado" | "crudo"
    edge_regla_en: str  # "edge" | "cloud"
    edge_buffer_ruta: str
    edge_buffer_max: int
    edge_lote: int
    edge_wan_caida: bool
    edge_latencia_wan_ms: int
    edge_cmd_reintentos: int

    @staticmethod
    def desde_entorno() -> "Ajustes":
        return Ajustes(
            mongo_uri=os.getenv("MONGO_URI", "mongodb://localhost:27017"),
            base_datos=os.getenv("MONGO_DB", "termic_guard"),
            mqtt_host=os.getenv("MQTT_HOST", "localhost"),
            mqtt_port=int(os.getenv("MQTT_PORT", "1883")),
            mqtt_usuario=os.getenv("MQTT_USUARIO") or None,
            mqtt_clave=os.getenv("MQTT_CLAVE") or None,
            edge_token=os.getenv("EDGE_TOKEN", "tg-edge-dev"),
            edge_umbral=float(os.getenv("EDGE_UMBRAL", "40.0")),
            edge_lecturas_regla=int(os.getenv("EDGE_LECTURAS_REGLA", "3")),
            edge_id=os.getenv("EDGE_ID", "edge-01"),
            edge_api_url=os.getenv("EDGE_API_URL", "http://localhost:8001"),
            edge_ventana=int(os.getenv("EDGE_VENTANA", "10")),
            edge_modo=os.getenv("EDGE_MODO", "agregado"),
            edge_regla_en=os.getenv("REGLA_EN", "edge"),
            edge_buffer_ruta=os.getenv("EDGE_BUFFER", "/datos/buffer.sqlite3"),
            edge_buffer_max=int(os.getenv("EDGE_BUFFER_MAX", "50000")),
            edge_lote=int(os.getenv("EDGE_LOTE", "100")),
            edge_wan_caida=os.getenv("EDGE_WAN_CAIDA", "false").lower() == "true",
            edge_latencia_wan_ms=int(os.getenv("EDGE_LATENCIA_WAN_MS", "0")),
            edge_cmd_reintentos=int(os.getenv("EDGE_CMD_REINTENTOS", "10")),
        )


AJUSTES = Ajustes.desde_entorno()
