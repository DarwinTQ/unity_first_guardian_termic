"""Piezas de procesamiento de flujo que comparten el Edge y el backend.

La misma regla se evalua en el Edge (respuesta local) o en el backend
(modo `REGLA_EN=cloud`, experimento B). Tenerla en un solo sitio garantiza
que el experimento compara *donde* se evalua, no dos reglas distintas.
"""

from __future__ import annotations

from collections import deque


class Ventana:
    """Ventana deslizante de los dos sensores de un nodo: deque(maxlen=N)."""

    def __init__(self, tamano: int) -> None:
        self.sensor1: deque[float] = deque(maxlen=tamano)
        self.sensor2: deque[float] = deque(maxlen=tamano)

    def agregar(self, sensor1: float, sensor2: float) -> tuple[float, float]:
        """Añade una lectura y devuelve la media movil de cada sensor."""
        self.sensor1.append(sensor1)
        self.sensor2.append(sensor2)
        return self.media()

    def media(self) -> tuple[float, float]:
        return (
            sum(self.sensor1) / len(self.sensor1),
            sum(self.sensor2) / len(self.sensor2),
        )

    def __len__(self) -> int:
        return len(self.sensor1)


class ReglaUmbral:
    """Dispara una vez cuando la media movil de cualquier sensor supera el
    umbral durante `lecturas` lecturas seguidas.

    Se rearma cuando la media vuelve a quedar por debajo: sin eso, un nodo
    caliente mandaria un comando por cada lectura.
    """

    def __init__(self, umbral: float, lecturas: int) -> None:
        self.umbral = umbral
        self.lecturas = lecturas
        self._seguidas: dict[str, int] = {}
        self._disparada: set[str] = set()

    def evaluar(self, nodo: str, media1: float, media2: float) -> bool:
        if max(media1, media2) <= self.umbral:
            self._seguidas[nodo] = 0
            self._disparada.discard(nodo)
            return False
        seguidas = self._seguidas.get(nodo, 0) + 1
        self._seguidas[nodo] = seguidas
        if seguidas >= self.lecturas and nodo not in self._disparada:
            self._disparada.add(nodo)
            return True
        return False
