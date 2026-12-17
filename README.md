# TermicGuard: gemelo digital de un data center

Sala de servidores en 3D, hecha con Unity, que refleja en tiempo real la temperatura y el ventilador de nodos ESP32 y permite controlarlos. Entre los nodos y la nube hay un Edge que filtra, decide y guarda los datos si se cae la conexión.

```mermaid
flowchart LR
    ESP["Nodos ESP32"] <-->|MQTT| B["Broker Mosquitto"]
    B <--> E["Edge"]
    E -->|HTTP por lotes| A["API + MongoDB"]
    A -->|estado deseado| B
    B -->|datos en vivo| U["Unity"]
    U <-->|REST: historial y órdenes| A
```

La arquitectura, los diagramas, los experimentos y las limitaciones están en **[DOC_TECNICO.md](DOC_TECNICO.md)**.

## Qué hace

- **Sala viva:** cada nodo es un rack. Aparece solo cuando el nodo envía su primer dato.
- **Control bidireccional:** enciendes el ventilador desde Unity y gira en 3D cuando el nodo lo confirma.
- **Estado del gemelo a la vista:** sincronizado, pendiente, divergente u offline.
- **Panel Edge · Resiliencia:** enlace con el backend, buffer, tráfico ahorrado, duplicados y tiempo de convergencia.
- **Tolerancia a fallos:** si cae la API o el broker, la escena sigue con el otro camino de datos.
- **Dos formas de verla:** cámara orbital o recorrido a pie en 1ª o 3ª persona.

## Requisitos

| Programa | Para qué |
|---|---|
| Unity **6000.6.12f1** | Abrir el proyecto (URP 17.6) |
| Docker Desktop | Broker, Edge, API y base de datos |
| Python 3 | Solo para simular nodos sin hardware |
| Arduino IDE | Solo para cargar el firmware en un ESP32 |

## Cómo ejecutarlo

**1. Levanta el backend**

```powershell
cd infra
docker compose up -d --build
```

Comprueba que `http://localhost:8001/` responde `"estado":"ok"`.

**2. Pon nodos a publicar.** Elige una opción:

- **Simulados**, desde la carpeta `infra`:

  ```powershell
  pip install paho-mqtt
  python servicios/herramientas/simulador_nodos.py --nodos 3 --intervalo 2
  ```

- **ESP32 reales:** en `arduino_ide/sensor/sensor.ino` ajusta `WIFI_SSID`, `WIFI_PASSWORD`, `MQTT_HOST` (la IPv4 actual de tu PC, con `ipconfig`) y `NODO_ID`, y cárgalo. Necesita las librerías **PubSubClient** y **ArduinoJson 7**. Cada placa debe tener un `NODO_ID` distinto; si lo dejas vacío, se genera a partir de su MAC.

**3. Abre Unity**

1. En Unity Hub: *Add → Add project from disk* y elige esta carpeta.
2. Abre `Assets/TermicGuard/Scenes/PlantaTermica.unity`.
3. Pulsa **Play** y haz clic en la ventana *Game*.

## Controles

| Vista general | |
|---|---|
| Arrastrar | Rotar la cámara |
| Rueda | Zoom |
| Clic en un rack | Abrir su panel |
| Doble clic en un rack | Enfocarlo |
| Doble clic en el suelo | Volver al encuadre general |
| `Tab` | Recorrer la sala a pie |

| A pie | |
|---|---|
| `W` `A` `S` `D` o flechas | Moverse |
| `Shift` izquierdo + adelante | Correr |
| `Espacio` | Saltar |
| `V` | Cambiar entre 1ª y 3ª persona |
| `Alt` izquierdo | Liberar el cursor mientras se mantiene |
| Clic | Inspeccionar el rack que miras |
| `Tab` o `Esc` | Volver a la vista general |

## Qué significan los colores

| Tira LED del rack | Estado | Significado |
|---|---|---|
| Verde | `SYNCED` | El nodo está como se pidió |
| Ámbar | `PENDING` | Orden enviada, sin confirmar |
| Magenta | `DIVERGED` | Una regla autónoma ganó a la orden |
| Gris | `OFFLINE` | El nodo está desconectado |

Las sondas van de azul (32 °C) a rojo (42 °C). Por encima de 40 °C el rack emite un resplandor naranja.

## Configuración

La conexión se cambia en `Assets/StreamingAssets/termicguard.json`, sin recompilar:

```json
{
  "host": "127.0.0.1",
  "puertoApi": 8001,
  "puertoWebSocket": 9001,
  "puertoTcp": 1883,
  "preferirWebSocket": true
}
```

Usa `127.0.0.1` si el backend corre en el mismo equipo, o la IP del otro equipo si no.

El umbral de alarma visual, la ventana de actividad y el intervalo de REST están en `Assets/TermicGuard/AjustesTermicGuard.asset`.

## Estructura

```text
Guardian_termic/
├── Assets/
│   ├── TermicGuard/            El gemelo digital
│   │   ├── Scenes/             PlantaTermica.unity
│   │   ├── Scripts/
│   │   │   ├── Config/         Ajustes de conexión
│   │   │   ├── Datos/          Contratos y estado central
│   │   │   ├── Servicios/      Clientes MQTT y REST
│   │   │   ├── Twin/           Sala, racks, cámara y personaje
│   │   │   └── UI/             Paneles y gráfica
│   │   ├── Plugins/            MQTTnet.dll
│   │   └── Tests/Editor/       Pruebas automáticas
│   └── StreamingAssets/        termicguard.json
├── infra/                      Docker: broker, Edge, API y experimentos
├── arduino_ide/sensor/         Firmware del ESP32
├── DOC_TECNICO.md              Documentación técnica
└── README.md
```

El resto de `Assets/` (`Scenes/GetStarted_Scene`, `Tutorials`, `SourceFiles`…) viene de la plantilla de inicio de Unity.

## Pruebas

- **Unity:** *Window → General → Test Runner → EditMode → Run All*.
- **Edge**, desde `infra`:

  ```powershell
  docker compose run --rm --no-deps edge python -m pytest -q pruebas
  ```

## Generar el ejecutable

*File → Build Profiles → Windows → Build*. `PlantaTermica` debe ser la primera escena de la lista. Para cambiar el servidor en un ejecutable ya generado, edita el `termicguard.json` de su carpeta `<nombre>_Data/StreamingAssets/`.

## Problemas frecuentes

| Síntoma | Solución |
|---|---|
| "API no disponible" | `docker start tg-api` y revisa `http://localhost:8001/` |
| "Broker MQTT no disponible" | `docker start tg-mosquitto`; comprueba `host` en `termicguard.json` |
| La sala está vacía | No hay nodos: arranca el simulador o enciende un ESP32 |
| El ESP32 no conecta | `MQTT_HOST` tiene una IP antigua, o el firewall bloquea el puerto 1883 |
| Un nodo queda en `PENDING` | Edge parado: `docker start tg-edge` |
| Hay muchos racks apagados | Son nodos de pruebas anteriores guardados en la base |
| Las teclas no responden | Haz clic dentro de la ventana *Game* |

## Limitaciones

Las temperaturas son simuladas por el firmware y el relay es el LED integrado del ESP32. El broker y la API no tienen autenticación de usuario ni TLS: úsalo solo en una red local de confianza. La lista completa está en [DOC_TECNICO.md](DOC_TECNICO.md#13-limitaciones).
