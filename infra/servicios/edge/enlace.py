"""Uplink del Edge al backend (simula la WAN): HTTP POST por lotes.

Un hilo vacia el buffer en orden. Solo borra lo que la API confirma; si la
API no responde, espera con backoff exponencial (1 s -> 30 s) y vuelve a
intentar el MISMO lote. El reenvio no duplica porque el backend inserta con
indice unico en event_id (ver ADR-002).
"""

from __future__ import annotations

import json
import logging
import threading
import time
import urllib.error
import urllib.request
from typing import Any, Callable

from .buffer import Buffer

log = logging.getLogger("edge.wan")

BACKOFF_MIN = 1.0
BACKOFF_MAX = 30.0
# Con el buffer vacio no hay POST que diga si el backend vive: se le hace ping.
PING_CADA = 5.0
# El estado del Edge viaja "a caballo" de un lote, pero no en todos: pesa mas
# que un agregado y falsearia R_trafico.
ESTADO_AL_BACKEND_CADA = 30.0


class EnlaceWan:
    def __init__(
        self,
        url: str,
        token: str,
        buffer: Buffer,
        tamano_lote: int,
        estado_edge: Callable[[], dict[str, Any]],
    ) -> None:
        self._url = url.rstrip("/")
        self._token = token
        self._buffer = buffer
        self._tamano_lote = tamano_lote
        self._estado_edge = estado_edge
        self._despertar = threading.Event()  # hay eventos nuevos
        self._reanudar = threading.Event()  # corta el backoff (control manual)
        self._parar = threading.Event()

        # Controlables en caliente (topico edge/control).
        self.caida_simulada = False
        self.latencia_ms = 0

        self.backend_ok = False
        self.mensajes_enviados = 0
        self.eventos_enviados = 0
        self.bytes_enviados = 0
        self._caida_desde: float | None = None
        self._estado_enviado = 0.0

    def despertar(self) -> None:
        self._despertar.set()

    def reanudar(self) -> None:
        """Reintenta ya, sin esperar al backoff (p. ej. al quitar la caida simulada)."""
        self._reanudar.set()
        self._despertar.set()

    def iniciar(self) -> None:
        threading.Thread(target=self._bucle, name="enlace-wan", daemon=True).start()

    def detener(self) -> None:
        self._parar.set()
        self.reanudar()

    # ------------------------------------------------------------------ bucle

    def _bucle(self) -> None:
        espera = BACKOFF_MIN
        while not self._parar.is_set():
            lote = self._buffer.lote(self._tamano_lote)
            if not lote:
                self._despertar.wait(PING_CADA)
                self._despertar.clear()
                if not self._buffer.pendientes:
                    self._marcar(self._ping())
                continue

            if self._enviar(lote):
                espera = BACKOFF_MIN
                continue  # quedan mas: sin pausa

            self._buffer.marcar_intento([e["event_id"] for e in lote])
            if self._reanudar.wait(espera):
                self._reanudar.clear()
                espera = BACKOFF_MIN
            else:
                espera = min(espera * 2, BACKOFF_MAX)

    def _enviar(self, lote: list[dict[str, Any]]) -> bool:
        if self.caida_simulada:
            self._marcar(False)
            return False

        envio: dict[str, Any] = {"eventos": lote}
        if time.monotonic() - self._estado_enviado >= ESTADO_AL_BACKEND_CADA:
            envio["estado_edge"] = self._estado_edge()
        cuerpo = json.dumps(envio).encode()
        try:
            respuesta = self._post("/edge/eventos", cuerpo)
        except urllib.error.HTTPError as error:
            # 401 = token distinto entre Edge y API: no es la red, avisarlo alto.
            log.warning("POST rechazado por la API: HTTP %s", error.code)
            self._marcar(False)
            return False
        except (OSError, ValueError) as error:
            log.debug("POST fallido: %s", error)
            self._marcar(False)
            return False

        confirmados = respuesta.get("ids_confirmados", [])
        self._marcar(True)  # antes de confirmar: el log cuenta lo que se reenvia
        if "estado_edge" in envio:
            self._estado_enviado = time.monotonic()
        self._buffer.confirmar(confirmados)
        self.mensajes_enviados += 1
        self.eventos_enviados += len(confirmados)
        self.bytes_enviados += len(cuerpo)
        if respuesta.get("duplicados"):
            log.info("backend ya tenia %d evento(s): confirmados sin duplicar", respuesta["duplicados"])
        # Si la API no confirmo nada (error parcial), no es exito: backoff.
        return bool(confirmados)

    def _post(self, ruta: str, cuerpo: bytes) -> dict[str, Any]:
        if self.latencia_ms:
            time.sleep(self.latencia_ms / 1000)  # latencia WAN emulada (ida)
        peticion = urllib.request.Request(
            self._url + ruta,
            data=cuerpo,
            method="POST",
            headers={"Content-Type": "application/json", "X-Edge-Token": self._token},
        )
        with urllib.request.urlopen(peticion, timeout=5) as r:
            return json.loads(r.read())

    def _ping(self) -> bool:
        if self.caida_simulada:
            return False
        try:
            with urllib.request.urlopen(self._url + "/", timeout=3) as r:
                return r.status == 200
        except OSError:
            return False

    def _marcar(self, ok: bool) -> None:
        if ok and not self.backend_ok:
            pendientes = self._buffer.pendientes
            caida = f" tras {time.time() - self._caida_desde:.0f} s" if self._caida_desde else ""
            log.info("WAN recuperada%s — reenviando %d eventos", caida, pendientes)
            self._caida_desde = None
        elif not ok and (self.backend_ok or self._caida_desde is None):
            self._caida_desde = self._caida_desde or time.time()
            log.warning("WAN caída — buffer=%d", self._buffer.pendientes)
        elif not ok:
            log.info("WAN caída — buffer=%d", self._buffer.pendientes)
        self.backend_ok = ok
