"""Acceso a MongoDB. Unico modulo que conoce el esquema de la base.

Colecciones
-----------
lecturas      : serie temporal de temperaturas (una por publicacion MQTT).
dispositivos  : estado actual de cada nodo, con `_id` = id del dispositivo,
                de modo que los upserts son idempotentes y sin duplicados.
eventos       : todo lo que sube el Edge (lectura, agregado, alarma,
                reportado, estado). Indice UNICO en event_id: reenviar un
                lote no duplica (ADR-002).
twins         : Digital Twin por nodo (`_id` = nodo): reported_state,
                desired_state, sync_status y ultimo_comando.
twin_historial: un documento por comando (cmd_id unico) con su T_conv.
edge_estado   : ultimo estado que reporto cada Edge (`_id` = edge_id).
"""

from __future__ import annotations

import logging
import uuid
from datetime import datetime, timezone
from typing import Any, Iterable

from pymongo import ASCENDING, DESCENDING, MongoClient, ReturnDocument
from pymongo.collection import Collection
from pymongo.database import Database
from pymongo.errors import BulkWriteError, DuplicateKeyError

from .ajustes import AJUSTES
from .modelos import LecturaEntrante

COLECCIONES = ("lecturas", "dispositivos", "eventos", "twins", "twin_historial", "edge_estado")
CODIGO_DUPLICADO = 11000

log = logging.getLogger("almacen")


def ahora_utc() -> datetime:
    """Marca de tiempo del servidor: el ESP32 no tiene reloj de tiempo real."""
    return datetime.now(timezone.utc)


class Almacen:
    """Repositorio sobre MongoDB. Instanciar una vez por proceso."""

    def __init__(self, uri: str | None = None, base_datos: str | None = None) -> None:
        self._cliente: MongoClient = MongoClient(
            uri or AJUSTES.mongo_uri,
            tz_aware=True,
            serverSelectionTimeoutMS=5000,
        )
        self._bd: Database = self._cliente[base_datos or AJUSTES.base_datos]

    # ---------------------------------------------------------------- setup

    @property
    def lecturas(self) -> Collection:
        return self._bd["lecturas"]

    @property
    def dispositivos(self) -> Collection:
        return self._bd["dispositivos"]

    @property
    def eventos(self) -> Collection:
        return self._bd["eventos"]

    @property
    def twins(self) -> Collection:
        return self._bd["twins"]

    @property
    def twin_historial(self) -> Collection:
        return self._bd["twin_historial"]

    @property
    def edge_estado(self) -> Collection:
        return self._bd["edge_estado"]

    def asegurar_indices(self) -> None:
        """Idempotente: se puede llamar en cada arranque."""
        # La garantia de "sin duplicados" vive en la base, no en el codigo.
        self.eventos.create_index("event_id", unique=True, name="event_id_unico")
        self.eventos.create_index([("nodo", ASCENDING), ("tipo", ASCENDING)], name="nodo_tipo")
        # Parcial: las lecturas anteriores al laboratorio 3 no tienen event_id.
        self.lecturas.create_index(
            "event_id",
            unique=True,
            name="lectura_event_id_unico",
            partialFilterExpression={"event_id": {"$exists": True}},
        )
        self.twin_historial.create_index("cmd_id", unique=True, name="cmd_id_unico")
        # Historial global, mas reciente primero.
        self.lecturas.create_index([("fecha", DESCENDING)], name="fecha_desc")
        # Historial filtrado por nodo: lo que pide el dashboard por dispositivo.
        self.lecturas.create_index(
            [("dispositivo", ASCENDING), ("fecha", DESCENDING)],
            name="dispositivo_fecha",
        )

    def ping(self) -> bool:
        try:
            self._cliente.admin.command("ping")
            return True
        except Exception:
            return False

    def cerrar(self) -> None:
        self._cliente.close()

    # -------------------------------------------------------------- escritura

    def guardar_lectura(
        self,
        lectura: LecturaEntrante,
        fecha: datetime | None = None,
        extra: dict[str, Any] | None = None,
    ) -> datetime:
        """Inserta la lectura y refresca el resumen del nodo.

        `fecha` la pone el Edge al recibir (no la base al insertar): un
        evento que paso dos minutos en el buffer conserva su hora de llegada.
        Devuelve la fecha usada.
        """
        fecha = fecha or ahora_utc()
        documento: dict[str, Any] = {
            "dispositivo": lectura.dispositivo,
            "sensor1": lectura.sensor1,
            "sensor2": lectura.sensor2,
            "fecha": fecha,
        }
        if lectura.rssi is not None:
            documento["rssi"] = lectura.rssi
        if lectura.uptime_ms is not None:
            documento["uptime_ms"] = lectura.uptime_ms
        documento.update(extra or {})

        try:
            self.lecturas.insert_one(documento)
        except DuplicateKeyError:
            return fecha  # ese event_id ya estaba persistido: idempotente

        # Una lectura implica que el nodo esta vivo, aunque su LWT dijese otra cosa.
        self.dispositivos.update_one(
            {"_id": lectura.dispositivo},
            {
                "$set": {
                    "estado": "online",
                    "vista_por_ultima_vez": fecha,
                    "ultima_lectura": {
                        "sensor1": lectura.sensor1,
                        "sensor2": lectura.sensor2,
                        "fecha": fecha,
                    },
                },
                "$setOnInsert": {"primera_vez": fecha},
            },
            upsert=True,
        )
        return fecha

    def marcar_estado(self, dispositivo: str, estado: str) -> None:
        """Registra el online/offline que publica el Last Will del nodo."""
        self.dispositivos.update_one(
            {"_id": dispositivo},
            {
                "$set": {"estado": estado, "vista_por_ultima_vez": ahora_utc()},
                "$setOnInsert": {"primera_vez": ahora_utc()},
            },
            upsert=True,
        )
        self._recalcular_sync(dispositivo, ahora_utc())

    # ------------------------------------------------------- eventos del Edge

    def guardar_eventos(self, eventos: list[dict[str, Any]]) -> dict[str, Any]:
        """Inserta un lote del Edge de forma idempotente.

        insert_many(ordered=False): un duplicado (E11000) no frena al resto.
        Un event_id se confirma si quedo en la base, ahora o en un envio
        anterior; solo los NUEVOS producen efectos (lectura, twin), asi que
        reenviar el mismo lote no repite nada.
        """
        guardado = ahora_utc()
        fallidos: set[int] = set()
        duplicados = 0
        try:
            if eventos:
                self.eventos.insert_many(
                    [{**e, "guardado": guardado} for e in eventos], ordered=False
                )
        except BulkWriteError as error:
            for fallo in error.details.get("writeErrors", []):
                fallidos.add(fallo["index"])
                if fallo["code"] == CODIGO_DUPLICADO:
                    duplicados += 1

        nuevos: list[dict[str, Any]] = []
        confirmados: list[str] = []
        for indice, evento in enumerate(eventos):
            if indice not in fallidos:
                nuevos.append(evento)
            elif not self.eventos.find_one({"event_id": evento["event_id"]}, {"_id": 1}):
                continue  # fallo real: no se confirma, el Edge lo reintentara
            confirmados.append(evento["event_id"])

        for evento in nuevos:
            try:
                self._aplicar_evento(evento)
            except Exception:  # queda en `eventos`; reintentar no lo arreglaria
                log.exception("Evento %s guardado pero no aplicado", evento["event_id"])
        return {
            "aceptados": len(nuevos),
            "duplicados": duplicados,
            "ids_confirmados": confirmados,
            "nuevos": nuevos,
        }

    def _aplicar_evento(self, evento: dict[str, Any]) -> None:
        tipo, nodo = evento.get("tipo"), evento["nodo"]
        if tipo == "lectura":
            lectura = LecturaEntrante.model_validate({**evento, "dispositivo": nodo})
            self.guardar_lectura(
                lectura,
                _fecha(evento.get("recibido")),
                {"event_id": evento["event_id"], "seq": lectura.seq,
                 "boot_id": lectura.boot_id, "relay": lectura.relay},
            )
        elif tipo == "agregado":
            # Un punto por ventana: las vistas de historial siguen
            # funcionando en modo agregado, con menos resolucion.
            lectura = LecturaEntrante(
                dispositivo=nodo,
                sensor1=evento["sensor1"]["media"],
                sensor2=evento["sensor2"]["media"],
                seq=evento["seq_hasta"],
                boot_id=0,
                relay=evento.get("relay", False),
            )
            self.guardar_lectura(
                lectura,
                _fecha(evento.get("ventana_fin")),
                {"event_id": evento["event_id"], "n": evento["n"],
                 "seq": evento["seq_hasta"], "relay": lectura.relay},
            )
        elif tipo == "reportado":
            self.aplicar_reportado(nodo, evento)
        elif tipo == "estado":
            self.marcar_estado(nodo, evento["estado"])
        # "alarma": solo queda registrada en `eventos`.

    def guardar_estado_edge(self, estado: dict[str, Any]) -> None:
        self.edge_estado.replace_one(
            {"_id": estado.get("edge_id", "edge")},
            {**estado, "recibido": ahora_utc()},
            upsert=True,
        )

    def listar_estado_edge(self) -> list[dict]:
        return list(self.edge_estado.find())

    def conteo_duplicados(self) -> dict[str, dict[str, int]]:
        """count(event_id) frente a count(distinct event_id): prueba del exp. E."""
        resultado = {}
        for nombre in ("eventos", "lecturas"):
            coleccion = self._bd[nombre]
            filtro = {"event_id": {"$exists": True}}
            repetidos = list(
                coleccion.aggregate(
                    [
                        {"$match": filtro},
                        {"$group": {"_id": "$event_id", "n": {"$sum": 1}}},
                        {"$match": {"n": {"$gt": 1}}},
                        {"$count": "n"},
                    ]
                )
            )
            resultado[nombre] = {
                "total": coleccion.count_documents(filtro),
                "distintos": len(coleccion.distinct("event_id", filtro)),
                "event_ids_repetidos": repetidos[0]["n"] if repetidos else 0,
            }
        return resultado

    # ---------------------------------------------------------- digital twin

    def cambiar_desired(
        self, nodo: str, relay: bool, por: str = "usuario", seq_disparo: int | None = None
    ) -> tuple[dict, dict]:
        """Registra la intencion y devuelve (twin, mensaje MQTT a publicar)."""
        t_command = ahora_utc()
        cmd_id = uuid.uuid4().hex[:12]
        twin = self.twins.find_one_and_update(
            {"_id": nodo},
            {
                "$inc": {"desired_state.version": 1},
                "$set": {
                    "desired_state.relay": relay,
                    "desired_state.ts": t_command,
                    "desired_state.por": por,
                    "sync_status": "PENDING",
                    "ultimo_comando": {"cmd_id": cmd_id, "t_command": t_command,
                                       "t_sync": None, "t_conv_ms": None},
                },
            },
            upsert=True,
            return_document=ReturnDocument.AFTER,
        )
        version = twin["desired_state"]["version"]
        self.twin_historial.insert_one(
            {"cmd_id": cmd_id, "nodo": nodo, "version": version, "relay": relay,
             "por": por, "t_command": t_command, "t_sync": None,
             "t_conv_ms": None, "resultado": "PENDING"}
        )
        self._recalcular_sync(nodo, t_command)
        mensaje = {"cmd_id": cmd_id, "relay": relay, "version": version,
                   "origen": "cloud" if por.startswith("regla") else "twin"}
        if seq_disparo is not None:
            mensaje["seq_disparo"] = seq_disparo
        return self.twins.find_one({"_id": nodo}), mensaje

    def aplicar_reportado(self, nodo: str, evento: dict[str, Any]) -> None:
        recibido = _fecha(evento.get("recibido")) or ahora_utc()
        self.twins.update_one(
            {"_id": nodo},
            {"$set": {"reported_state": {
                "relay": evento["relay"], "version": evento["version"],
                "cmd_id": evento.get("cmd_id"), "seq": evento["seq"],
                "temp1": evento.get("temp1"), "temp2": evento.get("temp2"),
                "origen": evento.get("origen", "twin"), "ts": recibido}}},
            upsert=True,
        )
        self._recalcular_sync(nodo, recibido)

    def _recalcular_sync(self, nodo: str, instante: datetime) -> None:
        """Unica regla de sync_status (ADR-003):

        OFFLINE  el nodo esta caido (LWT), pase lo que pase con el resto.
        PENDING  no hay reportado con la version del desired.
        SYNCED   reportado.version >= desired.version y mismo relay.
        DIVERGED misma version y distinto relay: gano la regla local de
                 seguridad. No se pisa; el twin lo enseña.
        """
        twin = self.twins.find_one({"_id": nodo})
        if twin is None:
            return
        reportado, deseado = twin.get("reported_state"), twin.get("desired_state")
        dispositivo = self.dispositivos.find_one({"_id": nodo}, {"estado": 1}) or {}

        if dispositivo.get("estado") == "offline":
            sync = "OFFLINE"
        elif deseado is None:
            sync = "SYNCED" if reportado else "PENDING"
        elif reportado is None or reportado["version"] < deseado["version"]:
            sync = "PENDING"
        elif reportado["relay"] == deseado["relay"]:
            sync = "SYNCED"
        else:
            sync = "DIVERGED"

        cambios: dict[str, Any] = {"sync_status": sync}
        comando = twin.get("ultimo_comando") or {}
        if sync in ("SYNCED", "DIVERGED") and comando.get("cmd_id") and comando.get("t_sync") is None:
            t_conv = round((instante - comando["t_command"]).total_seconds() * 1000, 1)
            cambios["ultimo_comando.t_sync"] = instante
            cambios["ultimo_comando.t_conv_ms"] = t_conv
            self.twin_historial.update_one(
                {"cmd_id": comando["cmd_id"]},
                {"$set": {"t_sync": instante, "t_conv_ms": t_conv, "resultado": sync}},
            )
        self.twins.update_one({"_id": nodo}, {"$set": cambios})

    def listar_twins(self) -> list[dict]:
        return list(self.twins.find().sort("_id", ASCENDING))

    def obtener_twin(self, nodo: str) -> dict | None:
        return self.twins.find_one({"_id": nodo})

    def historial_twin(self, nodo: str, limite: int = 50) -> list[dict]:
        return list(
            self.twin_historial.find({"nodo": nodo}).sort("t_command", DESCENDING).limit(limite)
        )

    def tiempos_convergencia(self) -> list[float]:
        return [
            d["t_conv_ms"]
            for d in self.twin_historial.find({"t_conv_ms": {"$ne": None}}, {"t_conv_ms": 1})
        ]

    # --------------------------------------------------------------- lectura

    def historial(
        self,
        limite: int = 50,
        dispositivo: str | None = None,
        desplazamiento: int = 0,
    ) -> list[dict]:
        """Lecturas mas recientes primero (el cliente invierte para graficar).

        `desplazamiento` pagina hacia atras en el tiempo: la vista de base de
        datos recorre la tabla sin traerse la coleccion entera.
        """
        filtro = {"dispositivo": dispositivo} if dispositivo else {}
        cursor = (
            self.lecturas.find(filtro)
            .sort("fecha", DESCENDING)
            .skip(desplazamiento)
            .limit(limite)
        )
        return list(cursor)

    def contar_lecturas(self, dispositivo: str | None = None) -> int:
        filtro = {"dispositivo": dispositivo} if dispositivo else {}
        return self.lecturas.count_documents(filtro)

    def ultima(self, dispositivo: str | None = None) -> dict | None:
        filtro = {"dispositivo": dispositivo} if dispositivo else {}
        return self.lecturas.find_one(filtro, sort=[("fecha", DESCENDING)])

    def listar_dispositivos(self) -> Iterable[dict]:
        return self.dispositivos.find().sort("_id", ASCENDING)

    # ------------------------------------------------------------ agregados

    def estadisticas(self, desde: datetime | None = None) -> list[dict]:
        """Resumen por nodo calculado en el servidor, no en el cliente.

        Mongo agrega sobre toda la serie; la app solo guarda una ventana de
        120 puntos, asi que estos minimos y maximos son los reales, no los
        de lo que hay en pantalla.

        El indice `dispositivo_fecha` cubre el $match por fecha y el $group.
        """
        etapas: list[dict[str, Any]] = []
        if desde is not None:
            etapas.append({"$match": {"fecha": {"$gte": desde}}})
        etapas.append(
            {
                "$group": {
                    "_id": "$dispositivo",
                    "lecturas": {"$sum": 1},
                    "sensor1_min": {"$min": "$sensor1"},
                    "sensor1_max": {"$max": "$sensor1"},
                    "sensor1_prom": {"$avg": "$sensor1"},
                    "sensor2_min": {"$min": "$sensor2"},
                    "sensor2_max": {"$max": "$sensor2"},
                    "sensor2_prom": {"$avg": "$sensor2"},
                    "rssi_prom": {"$avg": "$rssi"},
                    "primera": {"$min": "$fecha"},
                    "ultima": {"$max": "$fecha"},
                }
            }
        )
        etapas.append({"$sort": {"_id": ASCENDING}})
        return list(self.lecturas.aggregate(etapas))

    def resumen_bd(self) -> dict:
        """Metadatos de la base para la vista de base de datos del dashboard.

        `collStats` no existe en todos los despliegues (Atlas serverless lo
        restringe), asi que el tamaño es opcional: el conteo y los indices
        se obtienen siempre.
        """
        colecciones = []
        for nombre in COLECCIONES:
            coleccion = self._bd[nombre]
            info: dict[str, Any] = {
                "nombre": nombre,
                "documentos": coleccion.count_documents({}),
                "indices": [
                    {
                        "nombre": clave,
                        "campos": [
                            f"{campo}:{orden}" for campo, orden in valor["key"]
                        ],
                    }
                    for clave, valor in coleccion.index_information().items()
                ],
                "bytes": None,
                "bytes_indices": None,
            }
            try:
                estadisticas = self._bd.command("collstats", nombre)
                info["bytes"] = estadisticas.get("size")
                info["bytes_indices"] = estadisticas.get("totalIndexSize")
            except Exception:  # pragma: no cover - depende del despliegue
                pass
            colecciones.append(info)

        return {
            "base_datos": self._bd.name,
            "servidor": self._version_servidor(),
            "colecciones": colecciones,
        }

    def _version_servidor(self) -> str | None:
        try:
            return self._cliente.server_info().get("version")
        except Exception:  # pragma: no cover - Mongo caido
            return None


def _fecha(valor: Any) -> datetime | None:
    """ISO 8601 que pone el Edge -> datetime con zona."""
    if isinstance(valor, datetime):
        return valor
    return datetime.fromisoformat(valor) if isinstance(valor, str) else None
