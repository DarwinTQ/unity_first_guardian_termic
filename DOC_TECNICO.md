# TermicGuard: documentación técnica

Gemelo digital de una sala de servidores. Nodos ESP32 miden temperatura y accionan un relay de refrigeración; un nodo Edge procesa y decide en local; un backend guarda la historia y el estado del gemelo; un cliente Unity muestra la sala en 3D y permite controlarla.

## Índice

1. [Correspondencia con la rúbrica](#1-correspondencia-con-la-rúbrica)
2. [Arquitectura](#2-arquitectura)
3. [Comunicación](#3-comunicación)
4. [Procesamiento en el Edge](#4-procesamiento-en-el-edge)
5. [Digital Twin](#5-digital-twin)
6. [Operación autónoma](#6-operación-autónoma)
7. [Resiliencia y recuperación de datos](#7-resiliencia-y-recuperación-de-datos)
8. [Persistencia](#8-persistencia)
9. [Cliente Unity](#9-cliente-unity)
10. [Firmware del ESP32](#10-firmware-del-esp32)
11. [Validación experimental](#11-validación-experimental)
12. [Decisiones de ingeniería](#12-decisiones-de-ingeniería)
13. [Limitaciones](#13-limitaciones)
14. [Puesta en marcha](#14-puesta-en-marcha)
15. [Guion de la demostración](#15-guion-de-la-demostración)
16. [Preguntas probables](#16-preguntas-probables)

---

## 1. Correspondencia con la rúbrica

| Criterio | Qué pide | Dónde se cumple | Cómo se demuestra |
|---|---|---|---|
| **Arquitectura e integración** | Modular, partición funcional, comunicación, persistencia, gestión de datos | §2, §3, §8 | Cuatro contenedores, firmware y cliente con contratos definidos |
| **Demostración y resiliencia** | Tiempo real, Edge, control bidireccional, autonomía, recuperación, sin duplicados | §4 a §7 | Guion de §15, con fallos provocados en vivo |
| **Validación experimental** | Latencia, tráfico, recuperación, convergencia | §11 | Experimentos A–F, reproducibles con un comando |
| **Presentación y dominio** | Justificar decisiones, reconocer limitaciones | §12, §13, §16 | Alternativas descartadas, límites y respuestas |

---

## 2. Arquitectura

### 2.1 Vista general

```mermaid
flowchart LR
    subgraph planta["Planta (LAN)"]
        ESP["ESP32<br/>mide, regla de seguridad,<br/>buffer en RAM"]
        MQ["Mosquitto<br/>broker MQTT<br/>1883 TCP · 9001 WebSocket"]
        EDGE["Edge (tg-edge)<br/>filtra, agrega, decide,<br/>buffer SQLite"]
    end
    subgraph nube["Backend"]
        API["API FastAPI (tg-api)<br/>8001"]
        DB[("MongoDB<br/>27017")]
    end
    UNITY["Cliente Unity<br/>gemelo 3D"]

    ESP -- "telemetria, reportado, estado" --> MQ
    MQ -- "cmd" --> ESP
    MQ <--> EDGE
    EDGE -- "HTTP POST por lotes (WAN)" --> API
    API <--> DB
    API -- "twin/nodo/desired" --> MQ
    MQ -- "en vivo, solo lectura" --> UNITY
    UNITY -- "REST: historial y PUT desired" --> API
```

El cliente tiene **dos caminos de datos independientes**: MQTT para lo que ocurre ahora y REST para lo persistido. Si uno falla, la escena sigue con el otro.

### 2.2 Partición funcional

Cada función está en la capa más cercana al dato que puede cumplirla.

| Función | Capa | Motivo |
|---|---|---|
| Medir, numerar (`seq`, `boot_id`) | Dispositivo | Solo el nodo sabe cuándo midió y si reinició |
| Regla de **seguridad** (41 / 39 °C) | Dispositivo | Debe funcionar sin WiFi, broker ni Edge |
| Filtrar, deduplicar, agregar | Edge | Reduce el tráfico antes de la WAN |
| Regla de **operación** (media móvil > 40 °C) | Edge | Responde en milisegundos sin cruzar la WAN |
| Guardar y reenviar | Edge | El enlace que falla es la WAN, y el Edge está a este lado |
| Traducir `desired` a comando y reconciliar | Edge | Sabe qué nodos están en línea |
| Historia, gemelo, `sync_status` | Backend | Una sola fuente de verdad |
| Visualizar y pedir cambios | Unity | No decide nada: muestra y envía intenciones |

### 2.3 Módulos

| Módulo | Tecnología | Responsabilidad | Código |
|---|---|---|---|
| Firmware | C++ / Arduino | Adquisición, actuador, autonomía | `arduino_ide/sensor/sensor.ino` |
| Broker | Mosquitto 2 | Mensajería | `infra/mosquitto/config/` |
| Edge | Python 3.12 | Flujo, regla, buffer, comandos | `infra/servicios/edge/` |
| API | FastAPI | Receptor del Edge, REST, gemelo | `infra/servicios/api/` |
| Común | Python | Contratos de datos, almacén, regla | `infra/servicios/comun/` |
| Base de datos | MongoDB 7 | Persistencia | volumen `mongo-datos` |
| Cliente | Unity 6 (URP) | Gemelo 3D | `Assets/TermicGuard/` |
| Experimentos | Python | Mediciones A–F | `infra/servicios/herramientas/` |

### 2.4 Despliegue

```mermaid
flowchart TB
    subgraph host["Laptop con Docker Compose"]
        direction LR
        m["tg-mosquitto<br/>vol: mosquitto-datos"]
        e["tg-edge<br/>vol: edge-datos"]
        a["tg-api"]
        g["tg-mongo<br/>vol: mongo-datos"]
        e --> m
        a --> m
        e --> a
        a --> g
    end
    n["ESP32 por WiFi"] -->|1883| m
    u["Unity"] -->|9001| m
    u -->|8001| a
```

Los tres volúmenes hacen que el buffer, la base y las sesiones del broker sobrevivan al reinicio de los contenedores.

---

## 3. Comunicación

### 3.1 Tópicos MQTT

Todos cuelgan de `termic_guard/`.

| Tópico | Sentido | QoS | Retenido | Contenido |
|---|---|---|---|---|
| `telemetria/<nodo>` | nodo → Edge, Unity | 0 (ESP32) | no | `sensor1, sensor2, rssi, uptime_ms, seq, boot_id, relay, retraso_ms?` |
| `estado/<nodo>` | nodo o Last Will | LWT 1 | sí | `online` / `offline` |
| `cmd/<nodo>` | Edge → nodo | 1 | no | `cmd_id, relay, version, origen` |
| `reportado/<nodo>` | nodo → Edge, Unity | 0 (ESP32) | sí | `relay, version, cmd_id, seq, temp1, temp2, origen, boot_id` |
| `twin/<nodo>/desired` | API → Edge | 1 | sí | `cmd_id, relay, version, origen` |
| `edge/estado` | Edge → Unity | 0 | sí | buffer, bytes, ahorro, duplicados, alarmas |
| `edge/agregado/<nodo>` | Edge → clientes | 0 | no | `seq, media1, media2, n` |
| `edge/control` | experimentos → Edge | 1 | no | `modo, wan_caida, regla_en, latencia_wan_ms` |

- **Retenido** en `estado`, `reportado` y `desired`: quien se conecta tarde recibe el último valor al instante.
- **Last Will**: si el nodo desaparece, el broker publica `offline` por él. Con un keepalive de 15 s tarda unos 22 s.
- El **id del nodo sale del tópico**, nunca del contenido. Un nodo mal configurado no puede escribir en la serie de otro.

### 3.2 API REST

| Método y ruta | Uso |
|---|---|
| `GET /` | Salud de la API y de MongoDB |
| `GET /dispositivos` · `GET /lecturas` | Nodos e historial |
| `GET /twins` · `GET /twins/{nodo}` | Estado del gemelo |
| `PUT /twins/{nodo}/desired` | Intención del usuario: **única escritura de Unity** |
| `GET /twins/{nodo}/historial` | Comandos con su tiempo de convergencia |
| `GET /metricas/twin` · `GET /metricas/edge` | Métricas |
| `GET /eventos/duplicados` | Prueba de idempotencia |
| `POST /edge/eventos` | Lotes del Edge, con `X-Edge-Token` |

Documentación interactiva en `http://localhost:8001/docs`.

### 3.3 Recorrido de una lectura

```mermaid
sequenceDiagram
    participant N as ESP32
    participant B as Broker
    participant E as Edge
    participant U as Unity
    participant A as API
    participant M as MongoDB

    N->>B: telemetria (seq, boot_id)
    par en vivo
        B->>U: telemetria
        U->>U: pinta sondas y gráfica
    and procesado
        B->>E: telemetria
        E->>E: filtra y actualiza la ventana
    end
    Note over E: cada 10 lecturas forma un agregado
    E->>E: INSERT en SQLite
    E->>A: POST /edge/eventos (lote)
    A->>M: insert_many (event_id único)
    A-->>E: ids_confirmados
    E->>E: DELETE solo de los confirmados
```

---

## 4. Procesamiento en el Edge

```mermaid
flowchart TD
    A["Mensaje de telemetría"] --> B{"¿JSON válido?"}
    B -- no --> X1["descarte: invalido"]
    B -- sí --> C{"¿event_id ya visto?"}
    C -- sí --> X2["descarte: duplicado"]
    C -- no --> D{"¿entre -10 y 85 °C?"}
    D -- no --> X3["descarte: rango"]
    D -- sí --> F{"¿salto mayor de 5 °C?"}
    F -- "sí, 1.º o 2.º seguido" --> X4["descarte: salto"]
    F -- "no, o 3.º seguido" --> G["Ventana deslizante<br/>de 10 lecturas"]
    G --> H["Publica la media móvil"]
    G --> I{"¿10 lecturas en el lote?"}
    I -- sí --> J["Evento agregado:<br/>media, mín, máx"]
    G --> K{"¿media > 40 °C<br/>3 veces seguidas?"}
    K -- sí --> L["cmd relay ON<br/>+ evento alarma"]
    J --> Q[("Buffer SQLite")]
    L --> Q
    Q --> W["Envío al backend"]
```

- **Por qué una media y no un valor suelto:** un pico aislado no debe encender la refrigeración; tres medias seguidas sí son una tendencia.
- **La regla se rearma** al bajar del umbral. Un nodo caliente genera un comando, no uno por lectura.
- **El pipeline es puro**, sin red ni disco, y por eso se prueba sin broker ni API (`infra/servicios/pruebas/test_edge.py`).
- **Modo crudo o agregado** y lugar de la regla (`edge` o `cloud`) se cambian en caliente. Así el experimento compara *dónde* se ejecuta la misma regla.

---

## 5. Digital Twin

### 5.1 Modelo

Cada nodo tiene un gemelo con dos estados separados: lo que **se quiere** y lo que **realmente hay**.

| Campo | Quién lo escribe | Significado |
|---|---|---|
| `desired_state` | Usuario, con `PUT` | Relay pedido y su `version`, que crece con cada cambio |
| `reported_state` | El nodo | Relay real, versión aplicada, temperaturas y `origen` |
| `sync_status` | Backend, con una única regla | Relación entre ambos |
| `ultimo_comando` | Backend | `cmd_id`, instantes y `t_conv_ms` |

El campo `origen` dice quién decidió el estado del relay: `twin` (usuario), `edge`, `cloud` o `local` (seguridad del nodo).

### 5.2 Control bidireccional

```mermaid
sequenceDiagram
    actor O as Operador
    participant U as Unity
    participant A as API
    participant B as Broker
    participant E as Edge
    participant N as ESP32

    O->>U: pulsa Encender ventilador
    U->>A: PUT /twins/nodo/desired
    A->>A: version + 1, PENDING
    A->>B: desired (retenido)
    B->>E: desired
    E->>N: cmd (QoS 1)
    alt sin respuesta en 2 s
        E->>N: reintento, mismo cmd_id (máx. 10)
    end
    N->>N: acciona el relay
    N->>B: reportado (retenido)
    B->>U: reportado: gira el ventilador 3D
    B->>E: reportado
    E->>A: evento reportado
    A->>A: SYNCED, calcula T_conv
```

El ventilador 3D gira solo cuando el nodo **confirma**. Unity nunca da por hecho que la orden se cumplió.

### 5.3 Estados de sincronización

```mermaid
stateDiagram-v2
    [*] --> PENDING: primer desired
    PENDING --> SYNCED: misma versión y mismo relay
    PENDING --> DIVERGED: misma versión, distinto relay
    SYNCED --> PENDING: nuevo desired
    SYNCED --> PENDING: el nodo reinició (versión 0)
    SYNCED --> DIVERGED: actúa una regla autónoma
    DIVERGED --> SYNCED: el nodo vuelve al valor pedido
    DIVERGED --> PENDING: nuevo desired
    SYNCED --> OFFLINE: Last Will
    PENDING --> OFFLINE: Last Will
    DIVERGED --> OFFLINE: Last Will
    OFFLINE --> PENDING: vuelve sin la versión vigente
    OFFLINE --> SYNCED: vuelve ya sincronizado
```

| Estado | Condición, en orden de evaluación | Color en Unity |
|---|---|---|
| `OFFLINE` | El Last Will dice que el nodo cayó | Gris |
| `PENDING` | `reported.version < desired.version` | Ámbar pulsante |
| `SYNCED` | Versión alcanzada y mismo relay | Verde |
| `DIVERGED` | Versión alcanzada y relay distinto | Magenta |

La regla está en `Almacen._recalcular_sync` y se replica en `CalculoSync.cs`, para que Unity responda al instante sin esperar a REST.

### 5.4 Reconciliación tras el reinicio de un nodo

El ESP32 guarda su versión en RAM: al reiniciar vuelve a `version 0` con el relay apagado. El Edge detecta el retroceso y reenvía el último `desired`.

```mermaid
sequenceDiagram
    participant N as ESP32
    participant E as Edge
    participant A as API

    Note over N,A: SYNCED con relay ON, versión 7
    N--xN: corte de energía
    N->>E: reportado v0, relay OFF, boot_id nuevo
    E->>A: evento reportado: el gemelo pasa a PENDING
    E->>E: 0 < 7 y sin comando pendiente
    E->>N: cmd v7, relay ON
    N->>E: reportado v7, relay ON
    E->>A: evento reportado: SYNCED
```

> **Fallo corregido.** Antes el Edge olvidaba el `desired` en cuanto convergía. Además, el primer reportado de dos arranques tenía el mismo `event_id` y se descartaba como duplicado. El gemelo mostraba `SYNCED, relay ON` con el relay real apagado, indefinidamente. Se arregló recordando el último `desired` e incluyendo `boot_id` en el identificador. El experimento D lo mide.

---

## 6. Operación autónoma

Hay dos niveles de decisión local, y ninguno usa el backend.

| Nivel | Condición | Acción | Sigue funcionando sin |
|---|---|---|---|
| Nodo | algún sensor > 41 °C; suelta < 39 °C | Relay ON / OFF | WiFi, broker, Edge, backend |
| Edge | media móvil > 40 °C, 3 veces | Relay ON | Backend, WAN |

```mermaid
stateDiagram-v2
    state "Relay OFF" as OFF
    state "ON por comando" as CMD
    state "ON por seguridad local" as SEG
    state "ON por ambos" as AMBOS
    [*] --> OFF
    OFF --> CMD: cmd ON (usuario o Edge)
    CMD --> OFF: cmd OFF
    OFF --> SEG: sensor > 41 °C
    SEG --> OFF: ambos < 39 °C
    CMD --> AMBOS: sensor > 41 °C
    AMBOS --> CMD: ambos < 39 °C
    AMBOS --> SEG: cmd OFF (queda DIVERGED)
    SEG --> AMBOS: cmd ON
```

El relay efectivo es `deseado OR alarma_local`: **la seguridad siempre gana y el gemelo lo muestra** como `DIVERGED` en lugar de ocultarlo. La histéresis de 2 °C evita que el relay conmute sin parar cerca del umbral.

La regla del Edge enciende pero no apaga: apagar queda en manos de una persona. Es una decisión conservadora (ADR-003).

---

## 7. Resiliencia y recuperación de datos

### 7.1 Qué pasa cuando falla cada pieza

| Falla | Qué sigue funcionando | Cómo se recupera |
|---|---|---|
| WiFi o broker | El nodo mide y se protege solo | Reenvía su buffer en RAM (60 lecturas, 5 min) |
| Edge | Telemetría en vivo y seguridad del nodo | El broker guarda hasta 1000 mensajes de su sesión |
| API, MongoDB o WAN | Todo lo local: regla, comandos del Edge, vista en vivo | Buffer SQLite (50 000 eventos) |
| Nodo | El resto de la planta | El Edge reenvía el `desired` |
| Unity | Todo | Al abrir carga el historial por REST |

### 7.2 Guardar y reenviar

```mermaid
stateDiagram-v2
    state "En línea, sin pendientes" as VACIO
    state "Enviando lote (hasta 100)" as ENV
    state "Caído: espera 1, 2, 4… 30 s" as ESP
    [*] --> VACIO
    VACIO --> ENV: evento nuevo
    VACIO --> VACIO: ping cada 5 s
    ENV --> ENV: confirmado, quedan más
    ENV --> VACIO: confirmado, buffer vacío
    ENV --> ESP: error o sin respuesta
    ESP --> ENV: reintenta el mismo lote
```

Cada evento se escribe en disco **antes** de intentar enviarlo y se borra **solo** cuando la API confirma su id. Por eso sobrevive también a un reinicio del propio Edge.

### 7.3 Por qué no hay duplicados

El transporte garantiza *al menos una vez*; la idempotencia en el destino lo convierte en *un solo efecto*. La clave es un `event_id` **determinista**, derivado del dato y no del envío:

| Evento | `event_id` |
|---|---|
| Lectura | `<nodo>:<boot_id>:<seq>` |
| Agregado | `<nodo>:<boot_id>:agg:<desde>-<hasta>` |
| Reportado | `<nodo>:rep:<boot_id>:<cmd_id>:<seq>:<relay>` |

```mermaid
flowchart LR
    D["Evento repetido"] --> F1{"LRU del Edge<br/>5000 ids"}
    F1 -- visto --> R1["descartado"]
    F1 -- nuevo --> F2{"SQLite<br/>PRIMARY KEY"}
    F2 -- existe --> R2["ignorado"]
    F2 -- nuevo --> F3{"MongoDB<br/>índice único"}
    F3 -- existe --> R3["confirmado<br/>sin repetir efectos"]
    F3 -- nuevo --> OK["guardado y aplicado<br/>una sola vez"]
```

La gráfica de Unity aplica el mismo criterio y descarta una lectura con `boot_id` y `seq` repetidos.

### 7.4 Hora correcta de los datos recuperados

El ESP32 no tiene reloj. Al reenviar su buffer añade `retraso_ms`, el tiempo que la lectura estuvo esperando, y el Edge lo resta a su hora de llegada. Sin ese campo, cinco minutos de lecturas aparecerían amontonadas en el instante de la reconexión.

---

## 8. Persistencia

```mermaid
erDiagram
    DISPOSITIVOS ||--o{ LECTURAS : genera
    DISPOSITIVOS ||--o| TWINS : "tiene gemelo"
    TWINS ||--o{ TWIN_HISTORIAL : registra
    DISPOSITIVOS ||--o{ EVENTOS : origina
    DISPOSITIVOS {
        string _id PK "id del nodo"
        string estado "online u offline"
        date vista_por_ultima_vez
        object ultima_lectura
    }
    LECTURAS {
        string event_id UK
        string dispositivo FK
        float sensor1
        float sensor2
        date fecha
        int n "lecturas agregadas"
    }
    TWINS {
        string _id PK "id del nodo"
        object desired_state
        object reported_state
        string sync_status
        object ultimo_comando
    }
    TWIN_HISTORIAL {
        string cmd_id UK
        string nodo FK
        int version
        bool relay
        float t_conv_ms
    }
    EVENTOS {
        string event_id UK
        string tipo
        string nodo FK
        date guardado
    }
    EDGE_ESTADO {
        string _id PK "id del Edge"
        int buffer_pendientes
        float r_trafico
    }
```

MongoDB no impone claves foráneas: las relaciones del diagrama son lógicas, por id de nodo.

| Índice | Colección | Para qué |
|---|---|---|
| `event_id` único | `eventos`, `lecturas` | Garantía final contra duplicados |
| `cmd_id` único | `twin_historial` | Un registro por comando |
| `dispositivo, fecha desc` | `lecturas` | Historial de un nodo |
| `fecha desc` | `lecturas` | Historial global |

---

## 9. Cliente Unity

### 9.1 Estructura

```mermaid
classDiagram
    class ControladorPlanta {
        +Registro
        +Mqtt
        +Convergencia
        +EnviarDeseado(id, relay)
    }
    class RegistroNodos {
        +Edge
        +AplicarTwin()
        +AplicarMensajeMqtt()
        +EdgeVivo()
    }
    class ServicioMqtt {
        +Conectado
        +Sacar()
    }
    class ApiRest {
        +Twins()
        +Lecturas()
        +PonerDeseado()
        +MetricasTwin()
    }
    class EstadoNodo {
        <<inmutable>>
        +Reportado
        +Deseado
        +Sync
    }
    class CalculoSync {
        <<estático>>
        +Calcular()
        +Visual()
    }
    ControladorPlanta *-- RegistroNodos
    ControladorPlanta *-- ServicioMqtt
    ControladorPlanta *-- ApiRest
    RegistroNodos o-- EstadoNodo
    RegistroNodos o-- VentanaLecturas
    RegistroNodos ..> CalculoSync
    GabineteNodo ..> RegistroNodos : lee
    PanelNodo ..> RegistroNodos : lee
    PanelEdge ..> RegistroNodos : lee
    BarraSuperior ..> RegistroNodos : lee
    ControladorPlanta o-- GabineteNodo
```

| Carpeta | Contenido |
|---|---|
| `Config` | Ajustes; `StreamingAssets/termicguard.json` los cambia sin recompilar |
| `Datos` | Contratos, estado central y ventana de lecturas. Sin dependencia de la escena |
| `Servicios` | MQTT (solo lectura) y REST |
| `Twin` | Sala, racks, cámara, personaje y cálculo de estados |
| `UI` | Paneles y gráfica |

### 9.2 Flujo de datos e hilos

```mermaid
flowchart LR
    M["Hilo de MQTTnet"] -->|encola| Q["ConcurrentQueue"]
    Q -->|"Update, máx. 1000 por frame"| R["RegistroNodos<br/>estado único"]
    H["REST cada 5 s"] -->|await, hilo principal| R
    R --> G["Racks 3D"]
    R --> P["Paneles"]
    P -->|"PUT desired"| H
```

- **Un solo estado central e inmutable por evento.** Las vistas solo leen, así que ninguna puede ver datos a medias.
- **Regla de fusión:** REST manda, salvo que MQTT ya trajera una versión posterior.
- **Unity no publica por MQTT.** Toda orden pasa por la API, que la versiona y la registra.
- **No hay lista fija de nodos.** Un rack aparece con el primer mensaje de un nodo nuevo.

### 9.3 Qué representa cada elemento

| Elemento 3D o panel | Dato real |
|---|---|
| Color de las sondas | T1 y T2, de azul (32 °C) a rojo (42 °C) |
| Resplandor naranja | Temperatura sobre 40 °C |
| Ventilador girando | `reported.relay = true` |
| Tira LED del rack | `sync_status` |
| LED de estado | Activo, sin señal u offline |
| Panel del nodo | Gemelo, gráfica de 10 min, comandos y T_conv |
| Panel **Edge · Resiliencia** | Enlace, buffer, tráfico ahorrado, duplicados, T_conv |

### 9.4 Vida de un nodo en pantalla

```mermaid
stateDiagram-v2
    state "Sin señal" as SS
    state "Activo" as ACT
    state "Offline" as OFF
    [*] --> SS: primer mensaje
    SS --> ACT: online y lectura de menos de 20 s
    ACT --> SS: 20 s sin lecturas
    ACT --> OFF: Last Will
    SS --> OFF: Last Will
    OFF --> SS: vuelve online
```

Se usan dos señales porque un nodo puede decir `online` y haber dejado de medir.

---

## 10. Firmware del ESP32

```mermaid
flowchart TD
    S["setup: relay OFF, boot_id aleatorio,<br/>WiFi y MQTT"] --> L["loop"]
    L --> W{"¿WiFi?"}
    W -- no --> W2["reintento cada 20 s,<br/>sin bloquear"]
    W -- sí --> Q{"¿MQTT?"}
    Q -- no --> Q2["reintento cada 3 s"]
    Q2 -- conectado --> V["online, suscribe a cmd,<br/>vacía el buffer, reportado"]
    Q -- sí --> C["atiende comandos"]
    W2 --> T
    V --> T
    C --> T
    Q2 -- falla --> T
    T{"¿5 s desde la<br/>última medida?"}
    T -- no --> L
    T -- sí --> M["mide y seq + 1"]
    M --> R["regla local 41 / 39 °C"]
    R --> P{"¿publica bien?"}
    P -- sí --> L
    P -- no --> B["guarda en el buffer<br/>circular de 60"]
    B --> L
```

Nada en `loop()` espera a la red. Por eso medir y proteger no dependen de la conexión. Un `cmd_id` ya aplicado solo vuelve a publicar el reportado, de modo que los reintentos del Edge no tienen efectos dobles.

---

## 11. Validación experimental

### 11.1 Método

Batería completa A–F del 16 de diciembre de 2026, ejecutada sobre esta versión del código en una pila Docker aislada con la base vacía. Datos, CSV y gráficas: [`infra/resultados/2026-12-16_013813`](infra/resultados/2026-12-16_013813/tabla.md).

| Exp. | Pregunta | Procedimiento | Muestras |
|---|---|---|---|
| A | ¿Cuánto tráfico ahorra el Edge? | 3 nodos a 1 lectura/s, 300 s por modo | 891 lecturas por modo |
| B | ¿Cuánto tarda la regla en actuar? | Misma regla en Edge y en la nube, WAN emulada de 50 y 150 ms | 20 por configuración |
| C | ¿Se recuperan los datos si cae el backend? | `tg-api` parada 120 s | 1 caída, 50 eventos |
| D | ¿Cuánto tarda en converger el gemelo? | Cambios de `desired`, nodo caído y reinicios | 30 cambios, 10 reinicios |
| E | ¿Hay duplicados? | Nodos que repiten el 20 % y reenvío de un lote | 63 repetidos y 20 reenviados |
| F | ¿Se recuperan los datos si cae el broker? | Broker parado 45 s, nodo con QoS 0 | 1 caída, 70 lecturas |

**Cómo se mide**

- **Reducción de tráfico:** `R = 1 − B_agregado / B_crudo`, en bytes de los cuerpos HTTP del Edge al backend.
- **Latencia de la regla:** desde que se publica la lectura que la dispara hasta que el nodo recibe el comando, con un único reloj.
- **Convergencia:** `T_conv = t(el Edge recibe el reportado con la versión pedida) − t(la API registra el comando)`.

### 11.2 Resumen

| Criterio | Resultado |
|---|---|
| Latencia de la regla, WAN 50 ms (mediana) | **15,8 ms** en el Edge frente a 121,9 ms en la nube: **7,7 veces** más rápida |
| Latencia de la regla, WAN 150 ms (mediana) | **5,7 ms** frente a 317,4 ms: **56 veces** más rápida |
| Reducción de tráfico | **83,0 %** |
| Recuperación tras caída del backend | **50 de 50** eventos, 0 duplicados |
| Recuperación tras caída del broker | **70 de 70** lecturas, 0 duplicadas |
| Convergencia del gemelo | **30 de 30**; media 45,2 ms, p95 50,4 ms |
| Reinicio del nodo | **10 de 10** recuperan su estado; mediana 67,8 ms |

### 11.3 A: reducción de tráfico

| Modo | Lecturas | Envíos HTTP | Bytes al backend | Bytes por lectura |
|---|---|---|---|---|
| Crudo | 891 | 609 | 233 447 | 262,0 |
| Agregado (ventana de 10) | 891 | 91 | 39 737 | 44,6 |
| **Reducción** | | **85,1 %** | **83,0 %** | |

![Tráfico hacia el backend](infra/resultados/2026-12-16_013813/A_trafico.png)

La ventana es de 10 lecturas, pero el ahorro no llega al 90 %: un agregado pesa más que una lectura (media, mínimo y máximo de dos sensores) y también se envían cambios de estado y contadores del Edge.

> **El panel de Unity muestra otro valor, cercano al 69 %.** Compara lo enviado con los 127 591 bytes que publicaron los nodos, no con el modo crudo. El modo crudo envía 1,8 veces lo que emiten los nodos, porque cada lectura viaja envuelta en un evento. Ambos números son correctos y responden a preguntas distintas.
>
> El contador del panel acumula desde que arrancó el Edge. Tras pocos minutos de uso marca algo menos (61 % a los dos minutos, en la prueba visual), y puede salir **negativo** si antes se usó el modo crudo. Se pone a cero con `docker restart tg-edge`.

### 11.4 B: latencia de la regla

| Regla en | WAN | Mediana | Media | Desv. | p95 | Máx. |
|---|---|---|---|---|---|---|
| **Edge** | 50 ms | **15,8** | 15,0 | 11,7 | 18,1 | 60,1 |
| Nube | 50 ms | 121,9 | 120,6 | 6,0 | 128,5 | 130,3 |
| **Edge** | 150 ms | **5,7** | 5,7 | 1,2 | 7,3 | 7,3 |
| Nube | 150 ms | 317,4 | 316,8 | 2,2 | 319,1 | 319,9 |

Valores en milisegundos.

![Latencia de la regla](infra/resultados/2026-12-16_013813/B_latencia_regla.png)

En la nube la latencia es aproximadamente **2 × WAN + 20 ms**: sube la lectura y baja el comando. En el Edge ese término desaparece. La diferencia entre 15,8 y 5,7 ms no se debe a la WAN, porque ese camino no la usa; su causa no se investigó. Se comparan medianas para que un valor aislado, como el de 60,1 ms, no distorsione el resultado.

### 11.5 C: caída del backend

| Métrica | Valor |
|---|---|
| Duración de la caída | 120 s |
| Eventos generados durante la caída | 38 |
| Pico del buffer | 36 en la caída, 47 antes de vaciarse |
| Tiempo hasta vaciarse desde que vuelve la API | 31,0 s |
| Eventos recuperados | 50 de 50 (100 %) |
| Duplicados en la base | 0 |

![Buffer del Edge durante la caída](infra/resultados/2026-12-16_013813/C_buffer.png)

El buffer sigue creciendo tras volver la API porque el Edge aún está esperando su siguiente reintento. Cuando lo hace, cae de 47 a 0 entre dos muestras, separadas unos 2 s. Los 31 s son **espera, no transmisión**, y tienen como techo el máximo de 30 s entre reintentos.

### 11.6 D: convergencia del gemelo

| Situación | Resultado |
|---|---|
| 30 cambios con el nodo en línea | 30 convergen; media 45,2, mediana 47,3, p95 50,4, máx. 51,3 ms |
| Cambio pedido con el nodo caído | El gemelo indica `OFFLINE` y converge 266 ms después de volver el nodo |
| 10 reinicios con el gemelo en `SYNCED` | 10 recuperan el estado pedido; mediana 67,8, máx. 72,5 ms |

![Distribución de T_conv](infra/resultados/2026-12-16_013813/D_convergencia.png)

Los tiempos se concentran entre 44 y 51 ms, salvo dos casos por debajo de 10 ms. Ese escalón de unos 40 ms es típico de las confirmaciones TCP retardadas, aunque esta causa es una hipótesis y no se ha comprobado.

El reinicio del nodo no funcionaba antes de la corrección de §5.4: en la prueba previa, a los 32 s el gemelo seguía en `SYNCED` con el relay real apagado.

### 11.7 E: ausencia de duplicados

| Prueba | Resultado |
|---|---|
| Lecturas repetidas por los nodos | 63 emitidas, 63 filtradas por el Edge |
| Reenvío del mismo lote de 20 eventos | 1.ª vez: 20 aceptados. 2.ª vez: 0 aceptados, 20 reconocidos como duplicados |
| `eventos`: total frente a distintos | 3471 = 3471 |
| `lecturas`: total frente a distintas | 3153 = 3153 |

### 11.8 F: caída del broker

| Métrica | Valor |
|---|---|
| Duración de la caída | 45 s |
| Lecturas guardadas en la RAM del nodo | 44 |
| Lecturas en la base | 70 de 70 (100 %), 0 duplicadas |
| Separación entre fechas (periodo real 1 s) | Mediana 1,0 s; un único hueco de 3,8 s |

Los 45 s sin broker quedan registrados con su hora correcta gracias a `retraso_ms`. El hueco de 3,8 s corresponde a lecturas que el broker retuvo hasta que el Edge reconectó y que llevan la hora de esa llegada.

### 11.9 Conclusiones

1. **Decidir en el Edge elimina la WAN del tiempo de respuesta.** La ventaja crece con la latencia del enlace: de 7,7 a 56 veces al pasar de 50 a 150 ms.
2. **Agregar reduce el tráfico un 83 %.** El coste es resolución: en el histórico queda un punto cada 10 lecturas, con su mínimo y su máximo.
3. **Una caída de 120 s del backend o de 45 s del broker retrasó los datos, pero no perdió ni duplicó ninguno.**
4. **El gemelo converge en unos 50 ms** y recupera la coherencia tras desconexiones y reinicios del nodo.
5. **La idempotencia se comprueba en la base**, no solo en el código: el total coincide con el número de identificadores distintos.

**Alcance.** Los nodos son simulados, la WAN es emulada y todo corre en un mismo equipo: las latencias absolutas serán mayores con WiFi real. C y F son una sola ejecución cada uno, con caídas menores que la capacidad de los buffers. Demuestran que el mecanismo funciona, no una tasa estadística de recuperación.

### 11.10 Cómo reproducirlo

```powershell
cd infra
pip install paho-mqtt matplotlib
python servicios/herramientas/experimentos.py --todos            # unos 27 min
python servicios/herramientas/experimentos.py --solo D F --rapido  # comprobación corta
```

**Detiene y arranca `tg-api` y `tg-mosquitto`** y escribe nodos `exp-*` en la base: no lo ejecutes durante una demostración.

---

## 12. Decisiones de ingeniería

| Decisión | Alternativa descartada | Por qué |
|---|---|---|
| Edge intermedio | Todo en la nube | Sin WAN no habría respuesta ni registro, y la regla pagaría la WAN dos veces |
| | Todo en el ESP32 | Su RAM no alcanza para horas de buffer y no ve la flota completa |
| MQTT en planta | HTTP desde el nodo | Publicación a varios clientes, Last Will y mensajes retenidos |
| SQLite para el buffer | Cola en memoria | Debe sobrevivir al reinicio del Edge |
| `event_id` determinista | UUID por envío | Con UUID, cada reenvío parecería un dato nuevo |
| `desired` y `reported` separados | Un solo campo `relay` | Un único campo no distingue una orden pendiente de una cumplida |
| La seguridad local gana | El usuario siempre manda | Nadie debe poder apagar la refrigeración a 41 °C por error |
| Versión monótona por gemelo | Comparar horas | El nodo no tiene reloj |
| `retraso_ms` relativo | Hora enviada por el nodo | No exige NTP y funciona sin internet |
| `queue_qos0_messages` en el broker | Subir el QoS en el nodo | PubSubClient solo publica con QoS 0 |
| Unity envía órdenes por REST | Publicar `cmd` por MQTT | Cada orden queda versionada, registrada y medida |

Los ADR-001 (partición), ADR-002 (idempotencia) y ADR-003 (conflictos) del proyecto original desarrollan las tres decisiones principales.

---

## 13. Limitaciones

**Dispositivo**
- Las temperaturas son **simuladas** en el ESP32 (paseo aleatorio de 32 a 42 °C). El relay es el LED integrado. Encender el ventilador no baja la temperatura: el lazo térmico no está cerrado.
- El buffer del nodo está en RAM: cubre 5 min y se pierde si se reinicia sin red.
- Publica con QoS 0. Las lecturas enviadas justo al caer el WiFi, antes de que el nodo lo detecte, se pueden perder.

**Edge**
- Hay un solo Edge: es un punto único de falla para procesar, subir datos y traducir comandos. No lo es para la vista en vivo ni para la seguridad del nodo.
- El lote en formación (hasta 9 lecturas por nodo) está en memoria. Si el Edge se reinicia, esas lecturas no llegan al histórico agregado.
- Las lecturas que el broker retuvo mientras el Edge estaba caído llevan la hora en que el Edge volvió.
- Tras una caída larga de la API, la espera creciente puede retrasar la recuperación hasta 30 s.

**Seguridad**
- Perfil de laboratorio: broker anónimo, sin TLS y API sin autenticación de usuario. El token del Edge viaja en claro. Fuera de la LAN harían falta TLS, usuarios y autorización.

**Medición**
- Todo corre en un mismo equipo y la latencia WAN es emulada: no modela pérdidas ni variación. Los nodos de los experimentos son simulados.
- El ahorro de tráfico compara bytes de contenido, sin cabeceras TCP/IP, MQTT ni HTTP.

---

## 14. Puesta en marcha

```powershell
# 1. Backend
cd infra
docker compose up -d --build
docker compose ps

# 2. Nodos simulados (opcional, sin hardware)
pip install paho-mqtt
python servicios/herramientas/simulador_nodos.py --nodos 3 --intervalo 2
```

**3. ESP32.** En `sensor.ino` ajusta `WIFI_SSID`, `WIFI_PASSWORD` y `MQTT_HOST` con la IPv4 **actual** de la laptop (`ipconfig`), y carga el programa. La IP cambia al cambiar de red.

**4. Unity.** Abre `Assets/TermicGuard/Scenes/PlantaTermica.unity` y pulsa Play. Si el backend está en otro equipo, cambia `host` en `Assets/StreamingAssets/termicguard.json`.

**Pruebas**

```powershell
cd infra
docker compose run --rm --no-deps edge python -m pytest -q pruebas
```

En Unity: *Window → General → Test Runner → EditMode → Run All*.

| Síntoma | Causa probable | Solución |
|---|---|---|
| El ESP32 no conecta | `MQTT_HOST` con una IP antigua, o firewall | Actualizar la IP; abrir el puerto 1883 |
| Aviso "API no disponible" | `tg-api` parado | `docker start tg-api` |
| Gemelo siempre `PENDING` | Edge parado | `docker start tg-edge` |
| El buffer no baja al volver la API | Espera de hasta 30 s | Esperar |
| Aparecen racks apagados antiguos | Nodos de pruebas anteriores en la base | Ver §15, preparación |

---

## 15. Guion de la demostración

**Preparación.** Los nodos de pruebas anteriores aparecen como racks apagados. Para empezar con la sala limpia hay que vaciar la base con `docker compose down -v`. Esto **borra todo el histórico**; los resultados de `infra/resultados/` se conservan.

| Min | Acción | Qué se ve en Unity | Qué demuestra |
|---|---|---|---|
| 0–1 | Play y simulador con 3 nodos | Los racks aparecen solos y se colorean | Integración en tiempo real |
| 1–2 | Señalar el panel **Edge · Resiliencia** | Sube el tráfico ahorrado | Procesamiento Edge |
| 2–3 | Seleccionar un nodo y encender el ventilador | `PENDING` → `SYNCED`, gira el ventilador (y el LED del ESP32) | Control bidireccional |
| 3–5 | `docker stop tg-api` | Enlace "caído"; el buffer sube y la escena sigue viva | Operación autónoma |
| 5–6 | `docker start tg-api` | El buffer vuelve a 0 (hasta 30 s) | Recuperación de datos |
| 6–7 | Abrir `http://localhost:8001/eventos/duplicados` | `event_ids_repetidos: 0` | Sin duplicados |
| 7–8 | Desconectar el ESP32 con el ventilador encendido y volver a conectarlo | `OFFLINE` → `PENDING` → `SYNCED` | Reconciliación |
| 8–9 | Mostrar las gráficas de §11 | | Validación experimental |

Para provocar una alarma a voluntad, detén el simulador anterior y ejecuta:

```powershell
python servicios/herramientas/simulador_nodos.py --nodos 1 --intervalo 1 --forzar-temp 41.5
```

---

## 16. Preguntas probables

**¿Qué hace que esto sea un gemelo digital y no un panel de control?**
Mantiene un modelo con estado propio de cada nodo (deseado y reportado), es bidireccional, y sabe y muestra cuándo difiere de la realidad.

**¿Qué pasa si se pide OFF con el nodo a 42 °C?**
Gana la seguridad local: el relay sigue encendido, el nodo reporta `origen: local` y el gemelo queda `DIVERGED` hasta bajar de 39 °C.

**¿Cómo saben que no hay duplicados?**
`event_id` tiene índice único en MongoDB, y el experimento E compara el total con el número de valores distintos.

**¿Existe la entrega exactamente una vez?**
No de extremo a extremo. Se combina entrega *al menos una vez* con un destino idempotente, y el resultado es un solo efecto por evento.

**¿Por qué el Edge tarda en vaciar el buffer?**
Casi todo es la espera entre reintentos, que crece hasta 30 s para no saturar una API que se está recuperando. El envío en sí es rápido.

**¿Y si falla el Edge?**
La vista en vivo y la seguridad del nodo continúan. Se detienen el registro y los comandos hasta que vuelve, y el broker le guarda los mensajes. Es la principal limitación; la mejora natural es un segundo Edge, que la deduplicación ya tolera.

**¿Qué mejorarían primero?**
Un sensor físico con relay real, para cerrar el lazo térmico. Después, TLS y autenticación.
