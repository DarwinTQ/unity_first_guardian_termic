/*
 * TermicGuard - Nodo sensor ESP32 (Laboratorio 3: Device del Edge/Twin)
 * ------------------------------------------------------------------
 * Publica dos temperaturas simuladas (32.0 - 42.0 C) en formato JSON
 * sobre MQTT cada INTERVALO_MS milisegundos, y obedece comandos del
 * Digital Twin sobre un actuador (LED integrado = "relay" de refrigeracion).
 *
 * El mismo binario sirve para N nodos: si NODO_ID se deja vacio, el
 * identificador se deriva de la MAC del chip (esp32-a4cf12), por lo
 * que se puede flashear la misma placa-tras-placa sin editar nada.
 *
 * Topicos:
 *   termic_guard/telemetria/<nodo>  -> lecturas JSON (seq, boot_id, relay)
 *   termic_guard/estado/<nodo>      -> "online" / "offline" (retenido, LWT)
 *   termic_guard/cmd/<nodo>         <- {"cmd_id","relay","version"} del Edge
 *   termic_guard/reportado/<nodo>   -> estado real del actuador (retenido)
 *
 * Operacion autonoma (sin WiFi ni broker):
 *   - Regla local de seguridad: relay ON si algun sensor > 41.0 C, OFF por
 *     debajo de 39.0 C (histeresis). No necesita red.
 *   - Buffer circular de BUFFER_LECTURAS lecturas en RAM; al reconectar se
 *     publican en orden con su seq original antes de las nuevas.
 *
 * Limitacion conocida: PubSubClient solo publica con QoS 0. Se compensa con
 * el seq (el Edge detecta huecos y duplicados por event_id) y con el buffer
 * local mientras no hay conexion. La suscripcion a cmd si es QoS 1.
 *
 * Librerias requeridas (Arduino IDE -> Gestor de librerias):
 *   - PubSubClient  (Nick O'Leary)
 *   - ArduinoJson   (Benoit Blanchon, v7)
 *
 * Placa: "ESP32 Dev Module" (paquete esp32 de Espressif)
 */

#include <ArduinoJson.h>
#include <PubSubClient.h>
#include <WiFi.h>

// ======================= CONFIGURACION =======================

// --- Red WiFi ---
const char* WIFI_SSID     = "Papitaa";
const char* WIFI_PASSWORD = "person123";

// --- Broker MQTT (IP de la laptop que corre docker compose) ---
const char* MQTT_HOST = "10.236.252.103";
const uint16_t MQTT_PORT = 1883;
const char* MQTT_USUARIO  = "";  // vacio = acceso anonimo (perfil local)
const char* MQTT_CLAVE    = "";

// --- Identidad del nodo ---
// Vacio => se deriva de la MAC. Rellenar solo si se quiere un nombre fijo.
const char* NODO_ID = "nodo444";

// --- Comportamiento ---
const uint32_t INTERVALO_MS = 5000;  // cada cuanto se publica una lectura
const float TEMP_MIN = 32.0f;
const float TEMP_MAX = 42.0f;
const float PASO_MAX = 0.4f;  // variacion maxima entre lecturas consecutivas

// --- Actuador y autonomia ---
const int PIN_RELAY = 2;           // LED integrado del ESP32 DevKit
const float ALARMA_ON = 41.0f;     // regla local: enciende por encima
const float ALARMA_OFF = 39.0f;    // y apaga por debajo (histeresis)
const size_t BUFFER_LECTURAS = 60; // lecturas guardadas sin conexion

// =============================================================

namespace {

const char* PREFIJO_TOPICO = "termic_guard";

WiFiClient wifi;
PubSubClient mqtt(wifi);

String nodoId;
String topicoTelemetria;
String topicoEstado;
String topicoCmd;
String topicoReportado;

// Estado del paseo aleatorio de cada sensor.
float sensor1;
float sensor2;

uint32_t ultimaPublicacion = 0;
uint32_t ultimoIntentoMqtt = 0;
uint32_t ultimoIntentoWifi = 0;

// Idempotencia: seq monotono por arranque + boot_id aleatorio.
uint32_t bootId = 0;
uint32_t seq = 0;

// Actuador: relay efectivo = lo que pidio el twin O la alarma local.
bool relayDeseado = false;
bool alarmaLocal = false;
uint32_t versionTwin = 0;
String ultimoCmdId = "";
String origenCmd = "twin";

// Buffer circular de payloads pendientes (RAM).
String pendientes[BUFFER_LECTURAS];
uint32_t medidaEn[BUFFER_LECTURAS];  // millis() de cada lectura guardada
size_t inicioBuffer = 0;
size_t totalBuffer = 0;

bool relayEfectivo() { return relayDeseado || alarmaLocal; }

void aplicarRelay() { digitalWrite(PIN_RELAY, relayEfectivo() ? HIGH : LOW); }

/// Identificador estable y legible derivado de la MAC: "esp32-a4cf12".
String idDerivadoDeMac() {
  uint64_t mac = ESP.getEfuseMac();
  char buffer[16];
  snprintf(buffer, sizeof(buffer), "esp32-%02x%02x%02x",
           (uint8_t)(mac >> 24), (uint8_t)(mac >> 32), (uint8_t)(mac >> 40));
  return String(buffer);
}

float aleatorioEnRango(float minimo, float maximo) {
  return minimo + (float)random(0, 10001) / 10000.0f * (maximo - minimo);
}

/// Paseo aleatorio acotado: oscila dentro de [TEMP_MIN, TEMP_MAX] sin saltos
/// bruscos, de modo que la grafica se parezca a un sensor real.
float siguienteTemperatura(float actual) {
  float propuesta = actual + aleatorioEnRango(-PASO_MAX, PASO_MAX);
  return constrain(propuesta, TEMP_MIN, TEMP_MAX);
}

// ------------------------------------------------------------- buffer local

void guardarEnBuffer(const String& payload) {
  const size_t fin = (inicioBuffer + totalBuffer) % BUFFER_LECTURAS;
  pendientes[fin] = payload;
  medidaEn[fin] = millis();
  if (totalBuffer < BUFFER_LECTURAS) {
    totalBuffer++;
  } else {
    inicioBuffer = (inicioBuffer + 1) % BUFFER_LECTURAS;  // se pierde la mas vieja
  }
}

/// Publica lo acumulado en orden. Si una publicacion falla, se detiene y lo
/// que queda espera a la siguiente vuelta.
void vaciarBuffer() {
  if (totalBuffer > 0) Serial.printf("[buf] reenviando %u lecturas\n", totalBuffer);
  while (totalBuffer > 0 && mqtt.connected()) {
    // Se anade cuanto espero la lectura: el Edge calcula con eso su hora real.
    String payload = pendientes[inicioBuffer];
    payload.remove(payload.length() - 1);  // quita la '}' final
    payload += ",\"retraso_ms\":" + String(millis() - medidaEn[inicioBuffer]) + "}";
    if (!mqtt.publish(topicoTelemetria.c_str(), payload.c_str())) return;
    pendientes[inicioBuffer] = "";
    inicioBuffer = (inicioBuffer + 1) % BUFFER_LECTURAS;
    totalBuffer--;
    mqtt.loop();
  }
}

// ---------------------------------------------------------------- twin

void publicarReportado() {
  if (!mqtt.connected()) return;
  JsonDocument doc;
  doc["relay"] = relayEfectivo();
  doc["version"] = versionTwin;
  if (ultimoCmdId.length() > 0) doc["cmd_id"] = ultimoCmdId;
  doc["seq"] = seq;
  doc["temp1"] = round(sensor1 * 10) / 10.0;
  doc["temp2"] = round(sensor2 * 10) / 10.0;
  doc["origen"] = (alarmaLocal && !relayDeseado) ? "local" : origenCmd.c_str();
  doc["boot_id"] = bootId;  // asi el Edge no confunde dos arranques

  char payload[256];
  const size_t escritos = serializeJson(doc, payload, sizeof(payload));
  mqtt.publish(topicoReportado.c_str(), (const uint8_t*)payload, escritos, true);
  Serial.printf("[rep] %s\n", payload);
}

/// Comando del Edge. Idempotente: un cmd_id ya aplicado solo re-publica el
/// reportado (el Edge reintenta hasta verlo).
void alRecibirComando(char* topico, byte* datos, unsigned int largo) {
  JsonDocument cmd;
  if (deserializeJson(cmd, datos, largo) || !cmd["relay"].is<bool>()) {
    Serial.println("[cmd] payload invalido");
    return;
  }
  const String cmdId = cmd["cmd_id"] | "";
  if (cmdId.length() > 0 && cmdId == ultimoCmdId) {
    publicarReportado();
    return;
  }
  relayDeseado = cmd["relay"].as<bool>();
  versionTwin = cmd["version"] | versionTwin;
  ultimoCmdId = cmdId;
  origenCmd = cmd["origen"] | "twin";
  aplicarRelay();
  Serial.printf("[cmd] %s v%u relay=%d -> efectivo=%d\n", cmdId.c_str(), versionTwin,
                relayDeseado, relayEfectivo());
  publicarReportado();
}

// -------------------------------------------------------------- conexion

/// Motivo real de la desconexion (codigos de esp_wifi_types.h); el status()
/// solo dice "6 = desconectado". Se imprime solo cuando cambia.
void alDesconectarWifi(WiFiEvent_t, WiFiEventInfo_t info) {
  static uint8_t anterior = 0;
  const uint8_t motivo = info.wifi_sta_disconnected.reason;
  if (motivo == anterior) return;
  anterior = motivo;
  const char* pista =
      motivo == 201 ? "no ve la red: nombre distinto o hotspot en 5 GHz" :
      motivo == 210 ? "seguridad incompatible: pon el hotspot en WPA2" :
      (motivo == 15 || motivo == 202 || motivo == 204) ? "clave incorrecta (o hotspot en WPA3)" :
      "";
  Serial.printf("[wifi] desconectado, motivo=%u %s\n", motivo, pista);
}

/// No bloquea: sin WiFi el nodo sigue midiendo, aplicando su regla local y
/// llenando el buffer. Reintenta cada 20 s: WPA + DHCP en un hotspot puede
/// tardar mas de 5 s, y reiniciar antes aborta el intento en curso.
/// Estado: 1 = no ve la red (nombre mal o red de 5 GHz), 4 = clave mal,
/// 6 = desconectado.
void mantenerWifi() {
  static bool avisado = false;
  if (WiFi.status() == WL_CONNECTED) {
    if (!avisado) Serial.printf("[wifi] conectado, IP %s\n", WiFi.localIP().toString().c_str());
    avisado = true;
    return;
  }
  avisado = false;
  if (ultimoIntentoWifi != 0 && millis() - ultimoIntentoWifi < 20000) return;
  ultimoIntentoWifi = millis();
  Serial.printf("[wifi] conectando a %s (estado=%d)\n", WIFI_SSID, WiFi.status());
  WiFi.disconnect();
  WiFi.begin(WIFI_SSID, WIFI_PASSWORD);
}

/// Intenta una reconexion MQTT. No bloquea: si falla, se reintenta en el
/// siguiente loop() pasados 3 s.
bool conectarMqtt() {
  if (mqtt.connected()) return true;
  if (WiFi.status() != WL_CONNECTED) return false;
  if (ultimoIntentoMqtt != 0 && millis() - ultimoIntentoMqtt < 3000) return false;
  ultimoIntentoMqtt = millis();

  Serial.printf("[mqtt] conectando a %s:%u ...\n", MQTT_HOST, MQTT_PORT);

  // Last Will: si el nodo se apaga o pierde la red, el broker publica
  // "offline" en su topico de estado y el dashboard lo marca caido.
  const bool conectado =
      (strlen(MQTT_USUARIO) > 0)
          ? mqtt.connect(nodoId.c_str(), MQTT_USUARIO, MQTT_CLAVE,
                         topicoEstado.c_str(), 1, true, "offline")
          : mqtt.connect(nodoId.c_str(), nullptr, nullptr,
                         topicoEstado.c_str(), 1, true, "offline");

  if (!conectado) {
    Serial.printf("[mqtt] fallo (rc=%d), reintento en 3 s\n", mqtt.state());
    return false;
  }

  mqtt.publish(topicoEstado.c_str(), "online", true);  // retenido
  mqtt.subscribe(topicoCmd.c_str(), 1);
  Serial.printf("[mqtt] ok  nodo=%s  boot_id=%u\n", nodoId.c_str(), bootId);
  vaciarBuffer();
  publicarReportado();
  return true;
}

void publicarLectura() {
  sensor1 = siguienteTemperatura(sensor1);
  sensor2 = siguienteTemperatura(sensor2);
  seq++;

  // Regla local de seguridad (histeresis): funciona sin red.
  const bool antes = relayEfectivo();
  const float pico = max(sensor1, sensor2);
  if (pico > ALARMA_ON) {
    alarmaLocal = true;
  } else if (pico < ALARMA_OFF) {
    alarmaLocal = false;
  }
  if (relayEfectivo() != antes) {
    aplicarRelay();
    Serial.printf("[local] relay -> %d (pico %.1f C)\n", relayEfectivo(), pico);
    publicarReportado();
  }

  // La fecha la pone el Edge: el ESP32 no tiene reloj de tiempo real.
  JsonDocument doc;
  doc["dispositivo"] = nodoId;
  doc["sensor1"] = round(sensor1 * 10) / 10.0;
  doc["sensor2"] = round(sensor2 * 10) / 10.0;
  doc["rssi"] = WiFi.RSSI();
  doc["uptime_ms"] = millis();
  doc["seq"] = seq;
  doc["boot_id"] = bootId;
  doc["relay"] = relayEfectivo();

  char payload[256];
  serializeJson(doc, payload, sizeof(payload));

  if (mqtt.connected() && mqtt.publish(topicoTelemetria.c_str(), payload)) {
    Serial.printf("[pub] %s\n", payload);
  } else {
    guardarEnBuffer(String(payload));
    Serial.printf("[buf] sin conexion: seq=%u guardada (%u/%u)\n", seq, totalBuffer,
                  BUFFER_LECTURAS);
  }
}

}  // namespace

void setup() {
  Serial.begin(115200);
  delay(200);

  pinMode(PIN_RELAY, OUTPUT);
  aplicarRelay();

  nodoId = (strlen(NODO_ID) > 0) ? String(NODO_ID) : idDerivadoDeMac();
  topicoTelemetria = String(PREFIJO_TOPICO) + "/telemetria/" + nodoId;
  topicoEstado = String(PREFIJO_TOPICO) + "/estado/" + nodoId;
  topicoCmd = String(PREFIJO_TOPICO) + "/cmd/" + nodoId;
  topicoReportado = String(PREFIJO_TOPICO) + "/reportado/" + nodoId;

  // Distinto en cada arranque: (boot_id, seq) nunca se repite entre reinicios.
  bootId = esp_random() & 0x7FFFFFFF;
  Serial.printf("\n=== TermicGuard :: nodo %s  boot_id=%u ===\n", nodoId.c_str(), bootId);

  // Semilla distinta por placa para que dos nodos no publiquen la misma serie.
  randomSeed((uint32_t)ESP.getEfuseMac());
  sensor1 = aleatorioEnRango(TEMP_MIN, TEMP_MAX);
  sensor2 = aleatorioEnRango(TEMP_MIN, TEMP_MAX);

  WiFi.mode(WIFI_STA);
  WiFi.setSleep(false);
  WiFi.onEvent(alDesconectarWifi, ARDUINO_EVENT_WIFI_STA_DISCONNECTED);
  mantenerWifi();

  mqtt.setServer(MQTT_HOST, MQTT_PORT);
  mqtt.setCallback(alRecibirComando);
  mqtt.setBufferSize(512);  // telemetria + reportado caben de sobra
  mqtt.setKeepAlive(15);
}

void loop() {
  mantenerWifi();
  if (conectarMqtt()) mqtt.loop();

  // Se mide siempre, haya red o no: la autonomia del nodo no depende del broker.
  if (millis() - ultimaPublicacion >= INTERVALO_MS) {
    ultimaPublicacion = millis();
    publicarLectura();
  }
  delay(10);
}
