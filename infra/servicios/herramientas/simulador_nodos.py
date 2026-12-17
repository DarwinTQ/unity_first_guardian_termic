"""Simulador de N nodos ESP32 sobre MQTT (para probar sin hardware).

Se comporta igual que el firmware `arduino_ide/sensor/sensor.ino`, de modo
que la pila no distingue un nodo simulado de uno real:
  * telemetria JSON con seq (monotono por arranque), boot_id y relay;
  * Last Will online/offline retenido;
  * comandos en termic_guard/cmd/<nodo> -> reportado RETENIDO en
    termic_guard/reportado/<nodo> (idempotente por cmd_id);
  * regla local de seguridad: relay ON si algun sensor > 41.0 C, OFF por
    debajo de 39.0 C (histeresis), aunque no haya broker;
  * buffer circular de 60 lecturas si se pierde el broker, reenviadas en
    orden y con su seq original al reconectar.

Uso (con la pila levantada):
    pip install paho-mqtt
    python simulador_nodos.py --nodos 3
    python simulador_nodos.py --nodos 1 --forzar-temp 41.5   # experimento B
    python simulador_nodos.py --nodos 3 --duplicar 0.2       # experimento E
"""

from __future__ import annotations

import argparse
import json
import random
import signal
import threading
import time
from collections import deque

import paho.mqtt.client as mqtt

PREFIJO = "termic_guard"
TEMP_MIN, TEMP_MAX = 32.0, 42.0
PASO_MAX = 0.4
# Al forzar una temperatura se sube por rampa: el Edge descarta saltos > 5 C.
PASO_FORZADO = 1.5
ALARMA_ON, ALARMA_OFF = 41.0, 39.0
BUFFER_LECTURAS = 60

_corriendo = True


class NodoSimulado:
    """Paseo aleatorio, actuador y conexion MQTT propios."""

    def __init__(
        self,
        nodo_id: str,
        host: str,
        puerto: int,
        forzar_temp: float | None = None,
        duplicar: float = 0.0,
        verboso: bool = True,
        qos: int = 1,
    ) -> None:
        self.id = nodo_id
        self.topico_telemetria = f"{PREFIJO}/telemetria/{nodo_id}"
        self.topico_estado = f"{PREFIJO}/estado/{nodo_id}"
        self.topico_cmd = f"{PREFIJO}/cmd/{nodo_id}"
        self.topico_reportado = f"{PREFIJO}/reportado/{nodo_id}"
        self.sensor1 = random.uniform(TEMP_MIN, 38.0)
        self.sensor2 = random.uniform(TEMP_MIN, 38.0)
        self.forzar_temp = forzar_temp
        self.duplicar = duplicar
        self.verboso = verboso
        self.qos = qos  # de la telemetria; el ESP32 real solo publica con 0
        self.inicio = time.time()

        self.boot_id = random.getrandbits(31)
        self.seq = 0
        self.relay_deseado = False  # lo que pidio el ultimo comando
        self.alarma_local = False  # regla de seguridad del propio nodo
        self.version = 0
        self.ultimo_cmd_id: str | None = None
        self.origen_cmd = "twin"
        self.duplicados_enviados = 0
        self.pendientes: deque[tuple[float, dict]] = deque(maxlen=BUFFER_LECTURAS)
        self._cerrojo = threading.Lock()

        self.cliente = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=nodo_id)
        self.cliente.will_set(self.topico_estado, "offline", qos=1, retain=True)
        self.cliente.on_connect = self._al_conectar
        self.cliente.on_message = self._al_recibir
        self.cliente.reconnect_delay_set(min_delay=1, max_delay=5)
        self.cliente.connect_async(host, puerto, keepalive=30)
        self.cliente.loop_start()

    @property
    def relay(self) -> bool:
        return self.relay_deseado or self.alarma_local

    # ------------------------------------------------------------- conexion

    def _al_conectar(self, cliente, _datos, _flags, codigo, _props=None) -> None:
        if codigo != 0:
            return
        cliente.publish(self.topico_estado, "online", qos=1, retain=True)
        cliente.subscribe(self.topico_cmd, qos=1)
        with self._cerrojo:
            atrasadas = list(self.pendientes)
            self.pendientes.clear()
        if atrasadas:
            self._log(f"reconectado: reenviando {len(atrasadas)} lecturas del buffer")
        for medida, datos in atrasadas:  # en orden, con su seq original
            datos["retraso_ms"] = int((time.monotonic() - medida) * 1000)
            cliente.publish(self.topico_telemetria, json.dumps(datos), qos=self.qos)
        self._publicar_reportado()

    def _al_recibir(self, _cliente, _datos, mensaje: mqtt.MQTTMessage) -> None:
        try:
            cmd = json.loads(mensaje.payload)
            relay, version = bool(cmd["relay"]), int(cmd["version"])
        except (ValueError, KeyError, TypeError):
            self._log(f"comando invalido: {mensaje.payload[:80]!r}")
            return
        cmd_id = str(cmd.get("cmd_id", ""))
        if cmd_id and cmd_id == self.ultimo_cmd_id:
            self._publicar_reportado()  # ya aplicado: solo se confirma otra vez
            return
        self.relay_deseado, self.version = relay, version
        self.ultimo_cmd_id, self.origen_cmd = cmd_id, cmd.get("origen", "twin")
        self._log(f"cmd {cmd_id} v{version} relay={relay} -> relay efectivo={self.relay}")
        self._publicar_reportado()

    def _publicar_reportado(self) -> None:
        origen = "local" if self.alarma_local and not self.relay_deseado else self.origen_cmd
        self.cliente.publish(
            self.topico_reportado,
            json.dumps(
                {
                    "relay": self.relay,
                    "version": self.version,
                    "cmd_id": self.ultimo_cmd_id,
                    "seq": self.seq,
                    "temp1": round(self.sensor1, 1),
                    "temp2": round(self.sensor2, 1),
                    "origen": origen,
                    "boot_id": self.boot_id,
                }
            ),
            qos=1,
            retain=True,
        )

    # ------------------------------------------------------------ lecturas

    def _siguiente(self, actual: float) -> float:
        if self.forzar_temp is not None:
            delta = self.forzar_temp - actual
            return actual + max(-PASO_FORZADO, min(PASO_FORZADO, delta))
        return min(TEMP_MAX, max(TEMP_MIN, actual + random.uniform(-PASO_MAX, PASO_MAX)))

    def publicar(self) -> None:
        self.sensor1 = self._siguiente(self.sensor1)
        self.sensor2 = self._siguiente(self.sensor2)
        self.seq += 1

        # Regla local con histeresis: funciona con o sin broker.
        antes = self.relay
        pico = max(self.sensor1, self.sensor2)
        if pico > ALARMA_ON:
            self.alarma_local = True
        elif pico < ALARMA_OFF:
            self.alarma_local = False
        if self.relay != antes:
            self._log(f"regla local: relay -> {self.relay} (pico {pico:.1f} C)")
            if self.cliente.is_connected():
                self._publicar_reportado()

        datos = {
            "dispositivo": self.id,
            "sensor1": round(self.sensor1, 1),
            "sensor2": round(self.sensor2, 1),
            "rssi": random.randint(-75, -45),
            "uptime_ms": int((time.time() - self.inicio) * 1000),
            "seq": self.seq,
            "boot_id": self.boot_id,
            "relay": self.relay,
        }
        if not self.cliente.is_connected():
            with self._cerrojo:
                self.pendientes.append((time.monotonic(), datos))
            self._log(f"sin broker: lectura seq={self.seq} al buffer ({len(self.pendientes)})")
            return
        payload = json.dumps(datos)
        self.cliente.publish(self.topico_telemetria, payload, qos=self.qos)
        if self.duplicar and random.random() < self.duplicar:
            self.cliente.publish(self.topico_telemetria, payload, qos=self.qos)  # experimento E
            self.duplicados_enviados += 1
        self._log(payload)

    def _log(self, texto: str) -> None:
        if self.verboso:
            print(f"[{self.id}] {texto}")

    def cerrar(self) -> None:
        self.cliente.publish(self.topico_estado, "offline", qos=1, retain=True)
        time.sleep(0.1)
        self.cliente.loop_stop()
        self.cliente.disconnect()


def main() -> None:
    parser = argparse.ArgumentParser(description="Simula nodos ESP32 por MQTT")
    parser.add_argument("--host", default="localhost", help="broker MQTT")
    parser.add_argument("--puerto", type=int, default=1883)
    parser.add_argument("--nodos", type=int, default=2, help="cuantos nodos simular")
    parser.add_argument("--intervalo", type=float, default=5.0, help="segundos")
    parser.add_argument("--forzar-temp", type=float, default=None,
                        help="lleva ambos sensores a esta temperatura (exp. B)")
    parser.add_argument("--duplicar", type=float, default=0.0,
                        help="fraccion de mensajes que se reenvian repetidos (exp. E)")
    parser.add_argument("--primero", type=int, default=1, help="numero del primer nodo")
    args = parser.parse_args()

    def apagar(*_):
        global _corriendo
        _corriendo = False

    signal.signal(signal.SIGINT, apagar)
    signal.signal(signal.SIGTERM, apagar)

    nodos = [
        NodoSimulado(f"sim-{i:02d}", args.host, args.puerto, args.forzar_temp, args.duplicar)
        for i in range(args.primero, args.primero + args.nodos)
    ]
    print(f"Simulando {len(nodos)} nodo(s) cada {args.intervalo}s. Ctrl+C para parar.\n")

    try:
        while _corriendo:
            for nodo in nodos:
                nodo.publicar()
            time.sleep(args.intervalo)
    finally:
        for nodo in nodos:
            nodo.cerrar()
        print("\nNodos detenidos.")


if __name__ == "__main__":
    main()
