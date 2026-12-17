using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace System.Runtime.CompilerServices
{
    // Necesario para 'init' y 'record' en el perfil .NET de Unity.
    internal static class IsExternalInit { }
}

namespace TermicGuard.Datos
{
    public enum SyncStatus { PENDING, SYNCED, DIVERGED, OFFLINE }

    public enum EstadoVisual { Activo, SinSenal, Offline }

    // DTOs inmutables: solo se crean al parsear (o con 'with'); nunca se modifican.

    public sealed record EstadoReportado
    {
        [JsonProperty("relay")] public bool Relay { get; init; }
        [JsonProperty("version")] public int Version { get; init; }
        [JsonProperty("cmd_id")] public string CmdId { get; init; }
        [JsonProperty("seq")] public long Seq { get; init; }
        [JsonProperty("temp1")] public float? Temp1 { get; init; }
        [JsonProperty("temp2")] public float? Temp2 { get; init; }
        [JsonProperty("origen")] public string Origen { get; init; }
    }

    public sealed record EstadoDeseado
    {
        [JsonProperty("relay")] public bool Relay { get; init; }
        [JsonProperty("version")] public int Version { get; init; }
    }

    /// <summary>ultimo_comando de un twin y cada entrada de /historial.</summary>
    public sealed record Comando
    {
        [JsonProperty("cmd_id")] public string CmdId { get; init; }
        [JsonProperty("t_command")] public string TComando { get; init; }
        [JsonProperty("t_sync")] public string TSync { get; init; }
        [JsonProperty("t_conv_ms")] public double? TConvMs { get; init; }
        [JsonProperty("relay")] public bool? Relay { get; init; }
    }

    /// <summary>Elemento de GET /twins (no se llama "Twin" para no chocar con el namespace TermicGuard.Twin).</summary>
    public sealed record TwinNodo
    {
        [JsonProperty("twin_id")] public string TwinId { get; init; }
        [JsonProperty("reported_state")] public EstadoReportado Reportado { get; init; }
        [JsonProperty("desired_state")] public EstadoDeseado Deseado { get; init; }
        [JsonProperty("sync_status")] public string SyncTexto { get; init; }
        [JsonProperty("ultimo_comando")] public Comando UltimoComando { get; init; }

        public SyncStatus? Sync => Enum.TryParse(SyncTexto, true, out SyncStatus s) ? s : (SyncStatus?)null;
    }

    /// <summary>Una lectura: de /lecturas (con fecha) o de telemetria/+ por MQTT (sin fecha: se pone al recibir).</summary>
    public sealed record Lectura
    {
        [JsonProperty("dispositivo")] public string Dispositivo { get; init; }
        [JsonProperty("sensor1")] public float? Sensor1 { get; init; }
        [JsonProperty("sensor2")] public float? Sensor2 { get; init; }
        [JsonProperty("fecha")] public DateTime? Fecha { get; init; }
        [JsonProperty("rssi")] public int? Rssi { get; init; }
        [JsonProperty("seq")] public long? Seq { get; init; }
        [JsonProperty("relay")] public bool? Relay { get; init; }
        [JsonProperty("n")] public int? N { get; init; }
        [JsonProperty("uptime_ms")] public long? UptimeMs { get; init; }
        [JsonProperty("boot_id")] public string BootId { get; init; }
        /// <summary>Tiempo que esperó en el buffer del nodo (0 = en vivo).</summary>
        [JsonProperty("retraso_ms")] public long RetrasoMs { get; init; }
    }

    /// <summary>Contadores que el Edge publica cada 2 s en edge/estado (retenido).</summary>
    public sealed record EstadoEdge
    {
        [JsonProperty("edge_id")] public string EdgeId { get; init; }
        [JsonProperty("backend_ok")] public bool BackendOk { get; init; }
        [JsonProperty("buffer_pendientes")] public int BufferPendientes { get; init; }
        [JsonProperty("buffer_descartados")] public int BufferDescartados { get; init; }
        [JsonProperty("bytes_crudos")] public long BytesCrudos { get; init; }
        [JsonProperty("bytes_enviados")] public long BytesEnviados { get; init; }
        [JsonProperty("r_trafico")] public double? RTrafico { get; init; }
        [JsonProperty("duplicados_filtrados")] public int DuplicadosFiltrados { get; init; }
        [JsonProperty("alarmas")] public int Alarmas { get; init; }
        [JsonProperty("cmd_pendientes")] public int CmdPendientes { get; init; }
        [JsonProperty("modo")] public string Modo { get; init; }
        [JsonProperty("regla_en")] public string ReglaEn { get; init; }
    }

    /// <summary>GET /metricas/twin: estadísticos de T_conv en ms.</summary>
    public sealed record MetricasTwin
    {
        [JsonProperty("n")] public int N { get; init; }
        [JsonProperty("p50")] public double? P50 { get; init; }
        [JsonProperty("p95")] public double? P95 { get; init; }
    }

    public sealed record UltimaLectura
    {
        [JsonProperty("sensor1")] public float? Sensor1 { get; init; }
        [JsonProperty("sensor2")] public float? Sensor2 { get; init; }
        [JsonProperty("fecha")] public DateTime? Fecha { get; init; }
    }

    public sealed record Dispositivo
    {
        [JsonProperty("dispositivo")] public string Id { get; init; }
        [JsonProperty("estado")] public string Estado { get; init; }
        [JsonProperty("vista_por_ultima_vez")] public DateTime? VistaPorUltimaVez { get; init; }
        [JsonProperty("ultima_lectura")] public UltimaLectura UltimaLectura { get; init; }
    }

    /// <summary>Parseo único para REST y MQTT. Fechas ISO sin zona se tratan como UTC.</summary>
    public static class JsonTG
    {
        static readonly JsonSerializer Serializador = JsonSerializer.Create(new JsonSerializerSettings
        {
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            DateParseHandling = DateParseHandling.None,
            MissingMemberHandling = MissingMemberHandling.Ignore,
        });

        static JToken Cargar(string json)
        {
            using var lector = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
            return JToken.Load(lector);
        }

        public static T Leer<T>(string json) => Cargar(json).ToObject<T>(Serializador);

        /// <summary>Acepta un arreglo o un objeto que envuelve un arreglo ({"historial":[...]}).</summary>
        public static List<T> LeerLista<T>(string json)
        {
            var token = Cargar(json);
            var arreglo = token as JArray
                          ?? (token as JObject)?.Properties().Select(p => p.Value).OfType<JArray>().FirstOrDefault();
            return arreglo?.ToObject<List<T>>(Serializador) ?? new List<T>();
        }
    }
}
