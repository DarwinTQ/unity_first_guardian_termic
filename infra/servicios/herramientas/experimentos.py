"""Experimentos A-F del Laboratorio 3, reproducibles y con resultados en disco.

Requisitos en la maquina que lo ejecuta (la pila ya levantada):
    pip install paho-mqtt matplotlib
    docker en el PATH (C para y arranca tg-api; F, tg-mosquitto)

Uso:
    python experimentos.py --todos --rapido          # ~6 min, para comprobar
    python experimentos.py --todos                   # version completa (~27 min)
    python experimentos.py --solo B D --repeticiones 20 --latencias 50 150

Salida en infra/resultados/<fecha>/: resumen.json (lo sirve GET /experimentos),
tabla.md, un CSV por experimento y graficas PNG.

Los nodos de prueba se llaman exp-* para no mezclarse con sim-* ni con los
ESP32 reales. Aun asi, A mide contadores globales del Edge: conviene parar
otros publicadores (`docker stop tg-sim`) antes de ejecutarlo.
"""

from __future__ import annotations

import argparse
import csv
import json
import statistics
import subprocess
import threading
import time
import urllib.request
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any, Callable

import paho.mqtt.client as mqtt

from simulador_nodos import NodoSimulado

PREFIJO = "termic_guard"
RAIZ = Path(__file__).resolve().parents[2]  # infra/
# Colores ya validados de la app (Paleta.latenciaApi / latenciaBroker).
VIOLETA, VERDE = "#7048E8", "#0CA678"


# ------------------------------------------------------------------ utilidades


def estadisticos(valores: list[float]) -> dict[str, float | None]:
    if not valores:
        return {"n": 0, "media": None, "desv": None, "p50": None, "p95": None, "max": None}
    ordenados = sorted(valores)
    return {
        "n": len(valores),
        "media": round(statistics.fmean(valores), 2),
        "desv": round(statistics.stdev(valores), 2) if len(valores) > 1 else 0.0,
        "p50": round(statistics.median(valores), 2),
        "p95": round(ordenados[min(len(ordenados) - 1, round(0.95 * (len(ordenados) - 1)))], 2),
        "max": round(ordenados[-1], 2),
    }


def esperar(condicion: Callable[[], Any], limite: float, paso: float = 0.05) -> Any:
    fin = time.monotonic() + limite
    while time.monotonic() < fin:
        valor = condicion()
        if valor:
            return valor
        time.sleep(paso)
    return None


class Pila:
    """Acceso a broker, API y docker desde el script."""

    def __init__(self, host: str, puerto: int, api: str, token: str) -> None:
        self.host, self.puerto, self.api, self.token = host, puerto, api.rstrip("/"), token
        self._estado: dict[str, Any] = {}
        self._recibido = 0.0
        self._oyentes: list[Callable[[str, bytes], None]] = []
        self.cliente = mqtt.Client(mqtt.CallbackAPIVersion.VERSION2, client_id=f"tg-exp-{uuid.uuid4().hex[:6]}")
        self.cliente.on_message = self._al_recibir
        self.cliente.on_connect = lambda c, *_: c.subscribe(
            [(f"{PREFIJO}/edge/estado", 0), (f"{PREFIJO}/cmd/+", 1)]
        )
        self.cliente.connect(host, puerto, keepalive=30)
        self.cliente.loop_start()
        if not esperar(lambda: self._estado, 10):
            raise SystemExit("No llega termic_guard/edge/estado: ¿esta tg-edge en marcha?")

    def _al_recibir(self, _c, _d, mensaje: mqtt.MQTTMessage) -> None:
        if mensaje.topic.endswith("/edge/estado"):
            self._estado = json.loads(mensaje.payload)
            self._recibido = time.monotonic()
        for oyente in list(self._oyentes):
            oyente(mensaje.topic, mensaje.payload)

    def escuchar(self, oyente: Callable[[str, bytes], None]) -> Callable[[], None]:
        self._oyentes.append(oyente)
        return lambda: self._oyentes.remove(oyente)

    def estado_edge(self, fresco: bool = True) -> dict[str, Any]:
        """Estado del Edge publicado DESPUES de esta llamada (cada 2 s)."""
        if fresco:
            desde = time.monotonic()
            esperar(lambda: self._recibido > desde, 5)
        return dict(self._estado)

    def control(self, **orden: Any) -> None:
        self.cliente.publish(f"{PREFIJO}/edge/control", json.dumps(orden), qos=1).wait_for_publish()
        time.sleep(0.3)

    def esperar_buffer_vacio(self, limite: float = 60) -> float | None:
        inicio = time.monotonic()
        ok = esperar(lambda: self.estado_edge()["buffer_pendientes"] == 0, limite, paso=0)
        return time.monotonic() - inicio if ok else None

    def http(self, metodo: str, ruta: str, cuerpo: Any = None, token: bool = False) -> Any:
        cabeceras = {"Content-Type": "application/json"}
        if token:
            cabeceras["X-Edge-Token"] = self.token
        datos = json.dumps(cuerpo).encode() if cuerpo is not None else None
        peticion = urllib.request.Request(self.api + ruta, data=datos, method=metodo, headers=cabeceras)
        with urllib.request.urlopen(peticion, timeout=10) as r:
            return json.loads(r.read())

    def api_viva(self) -> bool:
        try:
            return self.http("GET", "/")["estado"] == "ok"
        except OSError:
            return False

    @staticmethod
    def docker(*args: str) -> None:
        subprocess.run(["docker", *args], check=True, capture_output=True)

    def cerrar(self) -> None:
        self.cliente.loop_stop()
        self.cliente.disconnect()


class Flota:
    """N nodos simulados publicando en un hilo propio."""

    def __init__(self, pila: Pila, n: int, intervalo: float, prefijo: str = "exp", **opciones: Any) -> None:
        self.nodos = [
            NodoSimulado(f"{prefijo}-{i:02d}", pila.host, pila.puerto, verboso=False, **opciones)
            for i in range(1, n + 1)
        ]
        self._parar = threading.Event()
        self._intervalo = intervalo
        esperar(lambda: all(n.cliente.is_connected() for n in self.nodos), 10)
        threading.Thread(target=self._bucle, daemon=True).start()

    def _bucle(self) -> None:
        while not self._parar.wait(self._intervalo):
            for nodo in self.nodos:
                nodo.publicar()

    def parar(self) -> None:
        self._parar.set()
        for nodo in self.nodos:
            nodo.cerrar()


def delta(antes: dict, despues: dict, *claves: str) -> dict[str, int]:
    return {c: despues[c] - antes[c] for c in claves}


# -------------------------------------------------------------- experimentos


def experimento_a(pila: Pila, cfg: argparse.Namespace) -> dict:
    """Crudo vs agregado: mensajes y bytes que cruzan la WAN."""
    duracion = 30 if cfg.rapido else 300
    pila.control(modo="crudo", regla_en="edge", wan_caida=False, latencia_wan_ms=0)
    filas, medidas = [], {}
    for modo in ("crudo", "agregado"):
        pila.control(modo=modo)
        pila.esperar_buffer_vacio()
        antes = pila.estado_edge()
        flota = Flota(pila, 3, cfg.intervalo)
        print(f"  A[{modo}] {duracion} s con 3 nodos...")
        time.sleep(duracion)
        flota.parar()
        pila.esperar_buffer_vacio()
        d = delta(antes, pila.estado_edge(), "mensajes_crudos", "bytes_crudos",
                  "mensajes_enviados", "bytes_enviados", "enviados")
        medidas[modo] = d
        filas.append({"modo": modo, "duracion_s": duracion, **d})
        print(f"     {d}")
    b_raw, b_edge = medidas["crudo"]["bytes_enviados"], medidas["agregado"]["bytes_enviados"]
    r = round(1 - b_edge / b_raw, 4) if b_raw else None
    _csv(cfg.salida / "A_trafico.csv", filas)
    _barras(cfg.salida / "A_trafico.png", "A. Bytes que cruzan la WAN",
            ["Cloud (crudo)", "Edge (agregado)"], [b_raw, b_edge], "bytes")
    return {
        "id": "A", "titulo": "Crudo vs agregado (trafico WAN)",
        "metricas": {
            "Duracion por modo [s]": duracion,
            "Mensajes WAN crudo": medidas["crudo"]["mensajes_enviados"],
            "Mensajes WAN agregado": medidas["agregado"]["mensajes_enviados"],
            "Bytes WAN crudo (B_raw)": b_raw,
            "Bytes WAN agregado (B_edge)": b_edge,
            "R_trafico = 1 - B_edge/B_raw": r,
        },
        "_tabla": medidas,
    }


def experimento_b(pila: Pila, cfg: argparse.Namespace) -> dict:
    """Latencia de la regla: lectura que dispara -> el nodo recibe el cmd.

    El propio script hace de nodo (exp-b): publica lecturas frias y luego
    calientes a ritmo fijo y cronometra con un unico reloj la publicacion
    de la lectura `seq_disparo` y la llegada del comando.
    """
    nodo, reps = "exp-b", cfg.repeticiones
    t_pub: dict[int, float] = {}
    comandos: list[tuple[float, dict]] = []
    quitar = pila.escuchar(
        lambda t, p: comandos.append((time.monotonic(), json.loads(p)))
        if t == f"{PREFIJO}/cmd/{nodo}" else None
    )
    seq, boot = 0, int(time.time()) & 0x7FFFFFFF

    def publicar(temp: float) -> None:
        nonlocal seq
        seq += 1
        t_pub[seq] = time.monotonic()
        pila.cliente.publish(f"{PREFIJO}/telemetria/{nodo}", json.dumps(
            {"sensor1": temp, "sensor2": temp - 2, "seq": seq, "boot_id": boot, "relay": False}), qos=1)

    def responder(cmd: dict) -> None:  # reportado, para que el twin converja
        pila.cliente.publish(f"{PREFIJO}/reportado/{nodo}", json.dumps(
            {"relay": cmd["relay"], "version": cmd["version"], "cmd_id": cmd.get("cmd_id"),
             "seq": seq, "origen": cmd.get("origen", "twin")}), qos=1, retain=True)

    pila.cliente.publish(f"{PREFIJO}/estado/{nodo}", "online", qos=1, retain=True)
    configuraciones = [(regla, lat) for lat in cfg.latencias for regla in ("edge", "cloud")]
    muestras, resumen = [], {}
    for regla, lat in configuraciones:
        pila.control(modo="crudo", regla_en=regla, latencia_wan_ms=lat, wan_caida=False)
        pila.esperar_buffer_vacio()
        valores = []
        for rep in range(reps):
            for _ in range(12):  # frio: la media baja y la regla se rearma
                publicar(35.0)
                time.sleep(0.1)
            time.sleep(1.0 + 2 * lat / 1000)
            comandos.clear()
            frontera = seq  # un reintento rezagado de la rep. anterior no cuenta
            publicar(38.5)
            llegada = None
            for _ in range(40):
                time.sleep(0.2)
                llegada = next((c for c in comandos if c[1].get("seq_disparo", -1) > frontera), None)
                if llegada:
                    break
                publicar(41.5)
            if llegada is None:
                print(f"  B[{regla} {lat} ms] rep {rep + 1}: sin comando (timeout)")
                continue
            t_cmd, cmd = llegada
            ms = (t_cmd - t_pub[cmd["seq_disparo"]]) * 1000
            valores.append(ms)
            muestras.append({"regla_en": regla, "latencia_wan_ms": lat, "rep": rep + 1, "latencia_ms": round(ms, 2)})
            responder(cmd)
            time.sleep(0.3)
        resumen[f"{regla}@{lat}"] = estadisticos(valores)
        print(f"  B[{regla} WAN {lat} ms] {resumen[f'{regla}@{lat}']}")
    quitar()
    pila.cliente.publish(f"{PREFIJO}/estado/{nodo}", "offline", qos=1, retain=True)
    pila.control(modo="agregado", regla_en="edge", latencia_wan_ms=0)

    _csv(cfg.salida / "B_latencia_regla.csv", muestras)
    graficar_b(cfg.salida / "B_latencia_regla.png", resumen)
    metricas = {}
    for k, s in resumen.items():
        regla, lat = k.split("@")
        # mediana: una pausa del host (Docker Desktop) mete un valor de decenas de s que arruina la media
        metricas[f"{regla.capitalize()} (WAN {lat} ms) mediana [ms]"] = s["p50"]
        metricas[f"{regla.capitalize()} (WAN {lat} ms) media [ms]"] = s["media"]
        metricas[f"{regla.capitalize()} (WAN {lat} ms) p95 [ms]"] = s["p95"]
        metricas[f"{regla.capitalize()} (WAN {lat} ms) max [ms]"] = s["max"]
    metricas["Repeticiones por configuracion"] = reps
    return {"id": "B", "titulo": "Regla en Cloud vs en Edge (latencia de respuesta)",
            "metricas": metricas, "_tabla": resumen}


def experimento_c(pila: Pila, cfg: argparse.Namespace) -> dict:
    """Backend caido N s: backlog, vaciado, recuperados y duplicados."""
    caida = 30 if cfg.rapido else 120
    pila.control(modo="agregado", regla_en="edge", wan_caida=False, latencia_wan_ms=0)
    pila.esperar_buffer_vacio()
    flota = Flota(pila, 3, cfg.intervalo)
    time.sleep(3)
    antes = pila.estado_edge()
    bd_antes = pila.http("GET", "/eventos/duplicados")["eventos"]["total"]

    serie: list[dict] = []
    inicio = time.monotonic()
    print(f"  C: docker stop tg-api{' tg-mongo' if cfg.tambien_mongo else ''} durante {caida} s")
    pila.docker("stop", "tg-api", *(["tg-mongo"] if cfg.tambien_mongo else []))
    while time.monotonic() - inicio < caida:
        serie.append({"t_s": round(time.monotonic() - inicio, 1),
                      "buffer": pila.estado_edge()["buffer_pendientes"], "fase": "caida"})
    maximo = max(s["buffer"] for s in serie)
    durante = pila.estado_edge()
    pila.docker("start", *(["tg-mongo"] if cfg.tambien_mongo else []), "tg-api")
    esperar(pila.api_viva, 60, paso=0.2)
    t_api = time.monotonic()
    bytes_api = durante["bytes_enviados"]
    while pila.estado_edge()["buffer_pendientes"] > 0 and time.monotonic() - t_api < 90:
        serie.append({"t_s": round(time.monotonic() - inicio, 1),
                      "buffer": pila._estado["buffer_pendientes"], "fase": "recuperacion"})
    vaciado = time.monotonic() - t_api
    serie.append({"t_s": round(time.monotonic() - inicio, 1), "buffer": 0, "fase": "recuperacion"})
    flota.parar()
    pila.esperar_buffer_vacio()
    despues = pila.estado_edge()
    dup = pila.http("GET", "/eventos/duplicados")
    generados = despues["eventos_generados"] - antes["eventos_generados"]
    en_bd = dup["eventos"]["total"] - bd_antes
    recuperados = round(100 * en_bd / generados, 2) if generados else None
    durante_caida = durante["eventos_generados"] - antes["eventos_generados"]

    _csv(cfg.salida / "C_buffer.csv", serie)
    _linea(cfg.salida / "C_buffer.png", "C. Buffer del Edge durante la caida",
           [s["t_s"] for s in serie], [s["buffer"] for s in serie], "eventos pendientes", caida)
    metricas = {
        "Caida del backend [s]": caida,
        "Eventos generados durante la caida": durante_caida,
        "Eventos generados en total": generados,
        "Backlog maximo": maximo,
        "Tiempo de vaciado desde que vuelve la API [s]": round(vaciado, 1),
        "Bytes reenviados en la recuperacion": despues["bytes_enviados"] - bytes_api,
        "Eventos nuevos en BD": en_bd,
        "Recuperados [%]": recuperados,
        "event_id repetidos en eventos": dup["eventos"]["event_ids_repetidos"],
        "event_id repetidos en lecturas": dup["lecturas"]["event_ids_repetidos"],
    }
    print(f"  C: {metricas}")
    return {"id": "C", "titulo": "Desconexion del backend (store-and-forward)", "metricas": metricas,
            "_tabla": {"msg": durante_caida, "bytes": despues["bytes_enviados"] - bytes_api,
                       "vaciado_ms": vaciado * 1000, "recuperados": recuperados}}


def experimento_d(pila: Pila, cfg: argparse.Namespace) -> dict:
    """T_conv = t(reportado == deseado) - t(comando), y convergencia tras reconectar."""
    cambios = 10 if cfg.rapido else 30
    pila.control(modo="agregado", regla_en="edge", wan_caida=False, latencia_wan_ms=0)
    flota = Flota(pila, 1, cfg.intervalo, prefijo="exp-d")
    nodo = flota.nodos[0].id
    time.sleep(2)

    def ordenar(relay: bool) -> tuple[str, float]:
        t0 = time.monotonic()
        twin = pila.http("PUT", f"/twins/{nodo}/desired", {"relay": relay})
        return twin["ultimo_comando"]["cmd_id"], t0

    def convergido(cmd_id: str) -> dict | None:
        twin = pila.http("GET", f"/twins/{nodo}")
        cmd = twin["ultimo_comando"]
        return twin if cmd["cmd_id"] == cmd_id and cmd["t_conv_ms"] is not None else None

    muestras, valores = [], []
    for i in range(cambios):
        cmd_id, t0 = ordenar(i % 2 == 0)
        twin = esperar(lambda: convergido(cmd_id), 15, paso=0.02)
        if twin is None:
            print(f"  D: cambio {i + 1} sin converger")
            continue
        t_conv = twin["ultimo_comando"]["t_conv_ms"]
        valores.append(t_conv)
        muestras.append({"cambio": i + 1, "relay": i % 2 == 0, "t_conv_ms": t_conv,
                         "visto_por_cliente_ms": round((time.monotonic() - t0) * 1000, 1),
                         "sync": twin["sync_status"]})
        time.sleep(0.3)
    print(f"  D: {estadisticos(valores)}")

    # Nodo caido durante el cambio: el twin queda OFFLINE y converge al volver.
    flota.parar()
    time.sleep(1.5)
    relay_final = cambios % 2 == 0
    cmd_id, t0 = ordenar(relay_final)
    estado_caido = esperar(lambda: pila.http("GET", f"/twins/{nodo}")["sync_status"] == "OFFLINE" or None, 5)
    time.sleep(5)
    t_vuelta = time.monotonic()
    flota = Flota(pila, 1, cfg.intervalo, prefijo="exp-d")
    twin = esperar(lambda: convergido(cmd_id), 30, paso=0.05)
    reconexion = {
        "Twin OFFLINE con el nodo caido": bool(estado_caido),
        "T_conv con nodo caido 5 s [ms]": twin["ultimo_comando"]["t_conv_ms"] if twin else None,
        "Convergencia tras reconectar [ms]": round((time.monotonic() - t_vuelta) * 1000, 1) if twin else None,
        "Sync final": twin["sync_status"] if twin else "sin converger",
    }
    print(f"  D (reconexion): {reconexion}")

    # Reinicio con el twin ya SYNCED: el nodo pierde la RAM (relay OFF, version 0).
    cmd_id, _ = ordenar(True)
    version = esperar(lambda: convergido(cmd_id), 15)["desired_state"]["version"]
    reinicios, tiempos = 3 if cfg.rapido else 10, []
    for _ in range(reinicios):
        flota.parar()
        time.sleep(1.5)
        t_arranque = time.monotonic()
        flota = Flota(pila, 1, cfg.intervalo, prefijo="exp-d")
        nuevo = flota.nodos[0]
        if esperar(lambda: nuevo.relay_deseado and nuevo.version == version, 15, paso=0.005):
            tiempos.append((time.monotonic() - t_arranque) * 1000)
        time.sleep(1)
    flota.parar()
    r = estadisticos(tiempos)
    reconexion |= {"Reinicios del nodo con twin SYNCED": reinicios, "Reinicios recuperados": len(tiempos),
                   "Arranque -> desired reaplicado p50 [ms]": r["p50"],
                   "Arranque -> desired reaplicado max [ms]": r["max"]}
    print(f"  D (reinicio): {r}")

    s = estadisticos(valores)
    _csv(cfg.salida / "D_convergencia.csv", muestras)
    _histograma(cfg.salida / "D_convergencia.png", "D. Tiempo de convergencia del twin", valores, "T_conv [ms]")
    return {
        "id": "D", "titulo": "Convergencia del Digital Twin",
        "metricas": {"Cambios de desired": cambios, "Convergidos": len(valores),
                     "T_conv media [ms]": s["media"], "T_conv desv. [ms]": s["desv"],
                     "T_conv p50 [ms]": s["p50"], "T_conv p95 [ms]": s["p95"],
                     "T_conv max [ms]": s["max"], **reconexion},
        "_tabla": {"n": cambios, "ok": len(valores), "media": s["media"]},
    }


def experimento_e(pila: Pila, cfg: argparse.Namespace) -> dict:
    """Duplicados: nodos que repiten el 20 % y re-POST del mismo lote."""
    duracion = 20 if cfg.rapido else 120
    pila.control(modo="crudo", regla_en="edge", wan_caida=False, latencia_wan_ms=0)
    pila.esperar_buffer_vacio()
    antes = pila.estado_edge()
    flota = Flota(pila, 3, cfg.intervalo, duplicar=cfg.duplicar)
    time.sleep(duracion)
    enviados_dup = sum(n.duplicados_enviados for n in flota.nodos)
    flota.parar()
    pila.esperar_buffer_vacio()
    filtrados = pila.estado_edge()["duplicados_filtrados"] - antes["duplicados_filtrados"]

    # Re-POST manual del mismo lote directamente al backend.
    lote = [{"tipo": "lectura", "event_id": f"exp-e:{uuid.uuid4().hex[:8]}:{i}", "nodo": "exp-e",
             "sensor1": 36.0, "sensor2": 37.0, "seq": i, "boot_id": 1, "relay": False,
             "recibido": datetime.now().astimezone().isoformat()} for i in range(20)]
    primero = pila.http("POST", "/edge/eventos", {"eventos": lote}, token=True)
    segundo = pila.http("POST", "/edge/eventos", {"eventos": lote}, token=True)
    dup = pila.http("GET", "/eventos/duplicados")
    pila.control(modo="agregado")

    metricas = {
        "Duplicados emitidos por los nodos": enviados_dup,
        "Duplicados filtrados por el Edge": filtrados,
        "Re-POST: aceptados 1.er envio": primero["aceptados"],
        "Re-POST: aceptados 2.o envio": segundo["aceptados"],
        "Re-POST: duplicados 2.o envio": segundo["duplicados"],
        "eventos: total": dup["eventos"]["total"],
        "eventos: distintos": dup["eventos"]["distintos"],
        "lecturas: total (con event_id)": dup["lecturas"]["total"],
        "lecturas: distintos": dup["lecturas"]["distintos"],
        "count == count distinct": dup["eventos"]["total"] == dup["eventos"]["distintos"]
        and dup["lecturas"]["total"] == dup["lecturas"]["distintos"],
    }
    _csv(cfg.salida / "E_duplicados.csv", [{"metrica": k, "valor": v} for k, v in metricas.items()])
    print(f"  E: {metricas}")
    return {"id": "E", "titulo": "Idempotencia (sin duplicados)", "metricas": metricas}


def experimento_f(pila: Pila, cfg: argparse.Namespace) -> dict:
    """Broker caido: el nodo sigue midiendo, guarda en su RAM y reenvia al volver.

    El nodo publica con QoS 0, como el ESP32 real. La caida es menor que su
    buffer (60 lecturas): mas alla se pierden las mas antiguas, por diseño.
    """
    caida = 20 if cfg.rapido else 45
    pila.control(modo="crudo", regla_en="edge", wan_caida=False, latencia_wan_ms=0)
    pila.esperar_buffer_vacio()
    inicio = datetime.now(timezone.utc)
    flota = Flota(pila, 1, 1.0, prefijo="exp-f", qos=0)
    nodo = flota.nodos[0]
    time.sleep(5)
    print(f"  F: docker stop tg-mosquitto durante {caida} s")
    pila.docker("stop", "tg-mosquitto")
    time.sleep(caida)
    en_ram = len(nodo.pendientes)
    pila.docker("start", "tg-mosquitto")
    t_broker = time.monotonic()
    esperar(nodo.cliente.is_connected, 30)
    reconexion = time.monotonic() - t_broker
    time.sleep(20)  # el Edge reconecta con backoff propio
    flota.parar()
    esperar(pila.cliente.is_connected, 30)
    pila.esperar_buffer_vacio()

    filas = [l for l in pila.http("GET", f"/lecturas?dispositivo={nodo.id}&limite=1000")
             if datetime.fromisoformat(l["fecha"]) >= inicio]
    filas.sort(key=lambda l: l["seq"])
    distintas = {l["seq"] for l in filas}
    fechas = [datetime.fromisoformat(l["fecha"]) for l in filas]
    huecos = [(b - a).total_seconds() for a, b in zip(fechas, fechas[1:])]
    pila.control(modo="agregado")
    _csv(cfg.salida / "F_broker.csv", [{"seq": l["seq"], "fecha": l["fecha"]} for l in filas])
    metricas = {
        "Caida del broker [s]": caida,
        "Lecturas generadas por el nodo": nodo.seq,
        "Guardadas en la RAM del nodo": en_ram,
        "Lecturas distintas en BD": len(distintas),
        "Recuperadas [%]": round(100 * len(distintas) / nodo.seq, 2),
        "Duplicadas en BD": len(filas) - len(distintas),
        "Reconexion del nodo [s]": round(reconexion, 1),
        "Hueco maximo entre fechas [s] (periodo 1 s)": round(max(huecos), 2) if huecos else None,
    }
    print(f"  F: {metricas}")
    return {"id": "F", "titulo": "Caida del broker (buffer en el nodo, QoS 0)", "metricas": metricas}


# -------------------------------------------------------------------- salida


def _csv(ruta: Path, filas: list[dict]) -> None:
    if not filas:
        return
    with ruta.open("w", newline="", encoding="utf-8") as f:
        escritor = csv.DictWriter(f, fieldnames=list(filas[0]))
        escritor.writeheader()
        escritor.writerows(filas)


def _plt():
    import matplotlib

    matplotlib.use("Agg")
    import matplotlib.pyplot as plt

    plt.rcParams.update({"axes.spines.top": False, "axes.spines.right": False, "font.size": 10})
    return plt


def _barras(ruta, titulo, etiquetas, valores, unidad, errores=None, colores=None):
    plt = _plt()
    fig, ax = plt.subplots(figsize=(7, 3.6))
    barras = ax.bar(etiquetas, valores, yerr=errores, capsize=4,
                    color=colores or [VIOLETA, VERDE][: len(valores)])
    ax.bar_label(barras, fmt="%.0f", padding=3)
    ax.set_title(titulo)
    ax.set_ylabel(unidad)
    fig.tight_layout()
    fig.savefig(ruta, dpi=130)
    plt.close(fig)


def _linea(ruta, titulo, x, y, unidad, caida_s):
    plt = _plt()
    fig, ax = plt.subplots(figsize=(7, 3.6))
    ax.step(x, y, where="post", color=VIOLETA)
    ax.axvspan(0, caida_s, color="#868E96", alpha=0.15, label="backend caido")
    ax.set_title(titulo)
    ax.set_xlabel("tiempo [s]")
    ax.set_ylabel(unidad)
    ax.legend(frameon=False)
    fig.tight_layout()
    fig.savefig(ruta, dpi=130)
    plt.close(fig)


def _histograma(ruta, titulo, valores, unidad):
    if not valores:
        return
    plt = _plt()
    fig, ax = plt.subplots(figsize=(7, 3.6))
    ax.hist(valores, bins=min(15, max(5, len(valores) // 2)), color=VIOLETA)
    ax.axvline(statistics.fmean(valores), color="#212529", linestyle="--", label="media")
    ax.set_title(titulo)
    ax.set_xlabel(unidad)
    ax.set_ylabel("comandos")
    ax.legend(frameon=False)
    fig.tight_layout()
    fig.savefig(ruta, dpi=130)
    plt.close(fig)


def graficar_b(ruta: Path, resumen: dict) -> None:
    claves = list(resumen)
    _barras(ruta, "B. Lectura -> comando (mediana)",
            [k.capitalize().replace("@", "\nWAN ") + " ms" for k in claves],
            [resumen[k]["p50"] or 0 for k in claves], "ms",
            colores=[VERDE if k.startswith("edge") else VIOLETA for k in claves])


def tabla_guia(res: dict[str, dict], cfg: argparse.Namespace) -> list[dict]:
    """La tabla de la guia, rellena con lo medido."""
    a, b, c, d = (res.get(k, {}).get("_tabla") for k in "ABCD")
    lat = cfg.latencias[0]
    fila = lambda esc, msg=None, byt=None, ms=None, rec=None, nota=None: {  # noqa: E731
        "escenario": esc, "msg_tx": msg, "bytes_wan": byt, "latencia_ms": ms, "recuperados_pct": rec, "nota": nota}
    return [
        fila("Cloud", a and a["crudo"]["mensajes_enviados"], a and a["crudo"]["bytes_enviados"],
             b and b.get(f"cloud@{lat}", {}).get("p50"), None,
             f"Modo crudo + regla en backend, WAN emulada {lat} ms"),
        fila("Edge", a and a["agregado"]["mensajes_enviados"], a and a["agregado"]["bytes_enviados"],
             b and b.get(f"edge@{lat}", {}).get("p50"), None,
             "Modo agregado + regla local en el Edge"),
        fila("Offline", c and c["msg"], c and c["bytes"], c and round(c["vaciado_ms"], 1), c and c["recuperados"],
             "Eventos durante la caida; latencia = tiempo de vaciado del buffer"),
        fila("Twin command", d and d["n"], None, d and d["media"],
             d and round(100 * d["ok"] / d["n"], 1) if d else None,
             "Latencia = T_conv medio; recuperados = % de comandos convergidos"),
    ]


def conclusiones(res: dict[str, dict], cfg: argparse.Namespace) -> list[str]:
    salida = []
    if "A" in res:
        m = res["A"]["metricas"]
        r = m["R_trafico = 1 - B_edge/B_raw"]
        salida.append(f"A: agregar en el Edge (una media por ventana de lecturas) redujo el trafico WAN "
                      f"de {m['Bytes WAN crudo (B_raw)']} B a {m['Bytes WAN agregado (B_edge)']} B: "
                      f"R_trafico = {r:.1%}." if r is not None else "A: sin datos suficientes.")
    if "B" in res:
        t = res["B"]["_tabla"]
        for lat in cfg.latencias:
            e, c = t.get(f"edge@{lat}", {}).get("p50"), t.get(f"cloud@{lat}", {}).get("p50")
            if e and c:
                salida.append(f"B: con WAN de {lat} ms la regla en el Edge responde en {e:.1f} ms (mediana) "
                              f"frente a {c:.1f} ms en la nube ({c / e:.0f}x); la del Edge no depende de la WAN.")
    if "C" in res:
        m = res["C"]["metricas"]
        salida.append(f"C: con el backend caido {m['Caida del backend [s]']} s el buffer llego a "
                      f"{m['Backlog maximo']} eventos y se vacio en {m['Tiempo de vaciado desde que vuelve la API [s]']} s "
                      f"tras volver la API (incluye la espera del backoff); recuperados {m['Recuperados [%]']} %, "
                      f"{m['event_id repetidos en eventos']} duplicados en BD.")
    if "D" in res:
        m = res["D"]["metricas"]
        salida.append(f"D: T_conv medio {m['T_conv media [ms]']} ms (p95 {m['T_conv p95 [ms]']} ms) en "
                      f"{m['Convergidos']}/{m['Cambios de desired']} cambios; con el nodo caido el twin quedo "
                      f"OFFLINE y convergio {m['Convergencia tras reconectar [ms]']} ms despues de reconectar. "
                      f"Tras reiniciar el nodo, {m['Reinicios recuperados']}/{m['Reinicios del nodo con twin SYNCED']} "
                      f"veces recupero su desired (p50 {m['Arranque -> desired reaplicado p50 [ms]']} ms).")
    if "E" in res:
        m = res["E"]["metricas"]
        salida.append(f"E: el Edge filtro {m['Duplicados filtrados por el Edge']} de "
                      f"{m['Duplicados emitidos por los nodos']} duplicados; el re-POST del mismo lote dio "
                      f"{m['Re-POST: aceptados 2.o envio']} aceptados y {m['Re-POST: duplicados 2.o envio']} duplicados; "
                      f"count == count distinct: {m['count == count distinct']}.")
    if "F" in res:
        m = res["F"]["metricas"]
        salida.append(f"F: con el broker caido {m['Caida del broker [s]']} s el nodo guardo "
                      f"{m['Guardadas en la RAM del nodo']} lecturas en RAM; llegaron a la BD "
                      f"{m['Lecturas distintas en BD']} de {m['Lecturas generadas por el nodo']} "
                      f"({m['Recuperadas [%]']} %), {m['Duplicadas en BD']} duplicadas "
                      f"(hueco maximo entre fechas {m['Hueco maximo entre fechas [s] (periodo 1 s)']} s).")
    return salida


def tabla_md(tabla: list[dict], res: dict[str, dict], concl: list[str]) -> str:
    v = lambda x: "—" if x is None else (f"{x:.1f}" if isinstance(x, float) else str(x))  # noqa: E731
    lineas = ["| Escenario | Msg TX | Bytes WAN | Latencia [ms] | Recuperados [%] |", "|---|---|---|---|---|"]
    lineas += [f"| {f['escenario']} | {v(f['msg_tx'])} | {v(f['bytes_wan'])} | {v(f['latencia_ms'])} | "
               f"{v(f['recuperados_pct'])} |" for f in tabla]
    lineas.append("")
    for e in res.values():
        lineas += [f"### {e['id']}. {e['titulo']}", "", "| Métrica | Valor |", "|---|---|"]
        lineas += [f"| {k} | {v(x)} |" for k, x in e["metricas"].items()]
        lineas.append("")
    lineas += ["### Conclusiones", ""] + [f"- {c}" for c in concl]
    return "\n".join(lineas) + "\n"


def main() -> None:
    p = argparse.ArgumentParser(description="Experimentos A-F del Laboratorio 3")
    p.add_argument("--host", default="localhost")
    p.add_argument("--puerto", type=int, default=1883)
    p.add_argument("--api", default="http://localhost:8001")
    p.add_argument("--token", default="tg-edge-dev")
    p.add_argument("--todos", action="store_true")
    p.add_argument("--solo", nargs="+", choices=list("ABCDEF"), default=[])
    p.add_argument("--rapido", action="store_true", help="version corta para comprobar")
    p.add_argument("--repeticiones", type=int, default=None, help="por configuracion (B)")
    p.add_argument("--latencias", type=int, nargs="+", default=[50, 150], help="WAN emulada [ms] (B)")
    p.add_argument("--intervalo", type=float, default=1.0, help="periodo de los nodos simulados [s]")
    p.add_argument("--duplicar", type=float, default=0.2)
    p.add_argument("--tambien-mongo", action="store_true", help="C para tambien tg-mongo")
    p.add_argument("--salida", type=Path, default=RAIZ / "resultados")
    cfg = p.parse_args()
    seleccion = list("ABCDEF") if cfg.todos else cfg.solo
    if not seleccion:
        p.error("indica --todos o --solo A B ...")
    cfg.repeticiones = cfg.repeticiones or (5 if cfg.rapido else 20)
    fecha = datetime.now().strftime("%Y-%m-%d_%H%M%S")
    cfg.salida = cfg.salida / fecha
    cfg.salida.mkdir(parents=True, exist_ok=True)

    pila = Pila(cfg.host, cfg.puerto, cfg.api, cfg.token)
    funciones = {"A": experimento_a, "B": experimento_b, "C": experimento_c,
                 "D": experimento_d, "E": experimento_e, "F": experimento_f}
    resultados: dict[str, dict] = {}
    try:
        for clave in seleccion:
            print(f"== Experimento {clave}")
            resultados[clave] = funciones[clave](pila, cfg)
    finally:
        pila.control(modo="agregado", regla_en="edge", wan_caida=False, latencia_wan_ms=0)
        pila.cerrar()

    tabla = tabla_guia(resultados, cfg)
    concl = conclusiones(resultados, cfg)
    resumen = {
        "fecha": fecha, "rapido": cfg.rapido, "repeticiones": cfg.repeticiones,
        "latencias_wan_ms": cfg.latencias, "tabla": tabla,
        "experimentos": [{k: v for k, v in e.items() if not k.startswith("_")} for e in resultados.values()],
        "conclusiones": concl,
    }
    (cfg.salida / "resumen.json").write_text(json.dumps(resumen, indent=2, ensure_ascii=False), encoding="utf-8")
    (cfg.salida / "tabla.md").write_text(tabla_md(tabla, resultados, concl), encoding="utf-8")
    print(f"\nResultados en {cfg.salida}")
    print("\n".join(concl))


if __name__ == "__main__":
    main()
