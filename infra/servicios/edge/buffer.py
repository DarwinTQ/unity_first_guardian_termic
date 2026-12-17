"""Buffer persistente del Edge (store-and-forward) sobre SQLite.

Cada evento se escribe aqui ANTES de intentar enviarlo, y solo se borra
cuando la API confirma su event_id. Asi un evento sobrevive a una caida de
la WAN y tambien a un reinicio del propio contenedor (el fichero vive en un
volumen).

Politica al llenarse (EDGE_BUFFER_MAX): se descarta el evento mas antiguo y
se cuenta en `descartados`. Se prefiere perder historia vieja a dejar de
registrar el presente; el contador hace visible la perdida.
"""

from __future__ import annotations

import json
import sqlite3
import threading
import time
from pathlib import Path
from typing import Any


class Buffer:
    def __init__(self, ruta: str, maximo: int) -> None:
        if ruta != ":memory:":
            Path(ruta).parent.mkdir(parents=True, exist_ok=True)
        # Un hilo inserta (MQTT) y otro vacia (enlace WAN): una conexion
        # compartida protegida con un cerrojo.
        self._bd = sqlite3.connect(ruta, check_same_thread=False, isolation_level=None)
        self._bd.execute("PRAGMA journal_mode=WAL")
        self._bd.execute(
            "CREATE TABLE IF NOT EXISTS pendientes ("
            " event_id TEXT PRIMARY KEY, payload TEXT NOT NULL,"
            " creado REAL NOT NULL, intentos INTEGER NOT NULL DEFAULT 0)"
        )
        self._cerrojo = threading.Lock()
        self._maximo = maximo
        self.descartados = 0

    def guardar(self, evento: dict[str, Any]) -> bool:
        """Encola un evento. Devuelve False si ese event_id ya estaba."""
        with self._cerrojo:
            if self._contar() >= self._maximo:
                self._bd.execute(
                    "DELETE FROM pendientes WHERE rowid ="
                    " (SELECT rowid FROM pendientes ORDER BY rowid LIMIT 1)"
                )
                self.descartados += 1
            cursor = self._bd.execute(
                "INSERT OR IGNORE INTO pendientes (event_id, payload, creado)"
                " VALUES (?, ?, ?)",
                (evento["event_id"], json.dumps(evento), time.time()),
            )
            return cursor.rowcount == 1

    def lote(self, tamano: int) -> list[dict[str, Any]]:
        """Los mas antiguos primero: el reenvio conserva el orden."""
        with self._cerrojo:
            filas = self._bd.execute(
                "SELECT payload FROM pendientes ORDER BY rowid LIMIT ?", (tamano,)
            ).fetchall()
        return [json.loads(payload) for (payload,) in filas]

    def confirmar(self, event_ids: list[str]) -> None:
        with self._cerrojo:
            self._bd.executemany(
                "DELETE FROM pendientes WHERE event_id = ?", [(e,) for e in event_ids]
            )

    def marcar_intento(self, event_ids: list[str]) -> None:
        with self._cerrojo:
            self._bd.executemany(
                "UPDATE pendientes SET intentos = intentos + 1 WHERE event_id = ?",
                [(e,) for e in event_ids],
            )

    @property
    def pendientes(self) -> int:
        with self._cerrojo:
            return self._contar()

    def _contar(self) -> int:
        return self._bd.execute("SELECT COUNT(*) FROM pendientes").fetchone()[0]

    def cerrar(self) -> None:
        self._bd.close()
