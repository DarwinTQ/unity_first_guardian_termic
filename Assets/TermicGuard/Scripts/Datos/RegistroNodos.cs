using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using TermicGuard.Twin;

namespace TermicGuard.Datos
{
    /// <summary>Estado fusionado de un nodo. Inmutable: cada evento produce una instancia nueva.</summary>
    public sealed record EstadoNodo(string Id)
    {
        public EstadoReportado Reportado { get; init; }
        public EstadoDeseado Deseado { get; init; }
        public SyncStatus Sync { get; init; } = SyncStatus.PENDING;
        public Comando UltimoComando { get; init; }
        /// <summary>"online" | "offline" | null (aún desconocido).</summary>
        public string Lwt { get; init; }
        public DateTime? UltimaLecturaUtc { get; init; }
        public float? T1 { get; init; }
        public float? T2 { get; init; }
        public int? Rssi { get; init; }
    }

    /// <summary>
    /// Único estado central: fusiona REST (autoritativo) y MQTT (vivo). Las vistas solo leen de aquí.
    /// Sin lista fija: un nodo existe en cuanto llega el primer dato suyo. Solo se usa desde el hilo principal.
    /// </summary>
    public sealed class RegistroNodos
    {
        readonly string prefijo;
        readonly int maxLecturas;
        readonly double ventanaActivoS;
        readonly Dictionary<string, EstadoNodo> nodos = new Dictionary<string, EstadoNodo>();
        readonly Dictionary<string, VentanaLecturas> lecturas = new Dictionary<string, VentanaLecturas>();

        public event Action<EstadoNodo> NodoAgregado;

        public RegistroNodos(string prefijoTopicos, int maxLecturas, double ventanaActivoS)
        {
            prefijo = prefijoTopicos;
            this.maxLecturas = maxLecturas;
            this.ventanaActivoS = ventanaActivoS;
        }

        public IEnumerable<EstadoNodo> Nodos => nodos.Values;
        public int Cantidad => nodos.Count;
        /// <summary>Último edge/estado recibido; null si aún no llegó ninguno.</summary>
        public EstadoEdge Edge { get; private set; }
        DateTime edgeVistoUtc;

        /// <summary>El Edge publica cada 2 s. edge/estado es retenido: sin este plazo, un Edge muerto parecería vivo.</summary>
        public bool EdgeVivo(DateTime ahoraUtc) => Edge != null && (ahoraUtc - edgeVistoUtc).TotalSeconds < 10;

        public EstadoNodo Obtener(string id) => id != null && nodos.TryGetValue(id, out var e) ? e : null;

        public IReadOnlyList<Lectura> Lecturas(string id) =>
            id != null && lecturas.TryGetValue(id, out var v) ? v.Items : Array.Empty<Lectura>();

        public EstadoVisual Visual(EstadoNodo e, DateTime ahoraUtc) =>
            CalculoSync.Visual(e.Lwt, e.UltimaLecturaUtc, ahoraUtc, ventanaActivoS);

        // ---------- REST ----------

        public void AplicarTwin(TwinNodo t)
        {
            if (string.IsNullOrEmpty(t?.TwinId)) return;
            var e = Actual(t.TwinId);
            // REST es autoritativo salvo que MQTT ya trajera una versión estrictamente posterior (ack aún no persistido).
            var reportado = e.Reportado != null && (t.Reportado == null || e.Reportado.Version > t.Reportado.Version)
                ? e.Reportado
                : t.Reportado;
            // Si MQTT ya trajo un reportado más nuevo que el de REST, el sync del servidor está atrasado: se recalcula.
            var sync = reportado == t.Reportado && t.Sync.HasValue
                ? t.Sync.Value
                : CalculoSync.Calcular(e.Lwt == "offline", reportado, t.Deseado);
            nodos[e.Id] = e with
            {
                Reportado = reportado,
                Deseado = t.Deseado,
                Sync = sync,
                UltimoComando = t.UltimoComando ?? e.UltimoComando,
            };
        }

        public void AplicarDispositivo(Dispositivo d)
        {
            if (string.IsNullOrEmpty(d?.Id)) return;
            var e = Actual(d.Id);
            var lwt = d.Estado == "online" || d.Estado == "offline" ? d.Estado : e.Lwt;
            var ul = d.UltimaLectura;
            if (ul?.Fecha != null && (e.UltimaLecturaUtc == null || ul.Fecha > e.UltimaLecturaUtc))
                e = e with { UltimaLecturaUtc = ul.Fecha, T1 = ul.Sensor1 ?? e.T1, T2 = ul.Sensor2 ?? e.T2 };
            nodos[e.Id] = ConLwt(e, lwt);
        }

        /// <summary>Precarga de /lecturas (ya invertida a orden cronológico).</summary>
        public void FusionarLecturas(string id, IReadOnlyList<Lectura> historicas)
        {
            Actual(id);
            lecturas[id].Fusionar(historicas);
        }

        // ---------- MQTT ----------

        /// <summary>Enruta un mensaje por su tópico. El id del nodo es el último segmento del tópico, nunca el payload.</summary>
        public bool AplicarMensajeMqtt(string topico, string contenido, DateTime ahoraUtc)
        {
            if (topico == null || !topico.StartsWith(prefijo, StringComparison.Ordinal)) return false;
            var resto = topico.Substring(prefijo.Length);
            if (resto == "edge/estado") return AplicarEdge(contenido, ahoraUtc);

            var corte = resto.LastIndexOf('/');
            if (corte <= 0 || corte == resto.Length - 1) return false;
            var tipo = resto.Substring(0, corte);
            var nodo = resto.Substring(corte + 1);
            if (string.IsNullOrWhiteSpace(contenido)) return false; // retenido borrado

            try
            {
                switch (tipo)
                {
                    case "telemetria":
                        AplicarTelemetria(nodo, JsonTG.Leer<Lectura>(contenido), ahoraUtc);
                        return true;
                    case "reportado":
                        AplicarReportado(nodo, JsonTG.Leer<EstadoReportado>(contenido));
                        return true;
                    case "estado":
                        nodos[nodo] = ConLwt(Actual(nodo), contenido.Trim().ToLowerInvariant());
                        return true;
                    default:
                        return false;
                }
            }
            catch (JsonException)
            {
                return false; // un payload roto no tumba el resto
            }
        }

        bool AplicarEdge(string contenido, DateTime ahoraUtc)
        {
            try { Edge = JsonTG.Leer<EstadoEdge>(contenido); }
            catch (JsonException) { return false; }
            edgeVistoUtc = ahoraUtc;
            return true;
        }

        void AplicarTelemetria(string id, Lectura l, DateTime ahoraUtc)
        {
            var fecha = ahoraUtc.AddMilliseconds(-l.RetrasoMs);
            var e = Actual(id);
            lecturas[id].Agregar(l with { Fecha = fecha });
            nodos[id] = e with { UltimaLecturaUtc = fecha, T1 = l.Sensor1 ?? e.T1, T2 = l.Sensor2 ?? e.T2, Rssi = l.Rssi };
        }

        void AplicarReportado(string id, EstadoReportado r)
        {
            // Lo vivo siempre gana (tras un reinicio la versión puede bajar). Misma regla del backend, sin esperar a REST.
            var e = Actual(id);
            nodos[id] = e with { Reportado = r, Sync = CalculoSync.Calcular(e.Lwt == "offline", r, e.Deseado) };
        }

        // ---------- interno ----------

        EstadoNodo Actual(string id)
        {
            if (nodos.TryGetValue(id, out var e)) return e;
            e = new EstadoNodo(id);
            nodos[id] = e;
            lecturas[id] = new VentanaLecturas(maxLecturas);
            NodoAgregado?.Invoke(e);
            return e;
        }

        static EstadoNodo ConLwt(EstadoNodo e, string lwt) =>
            lwt == e.Lwt ? e : e with { Lwt = lwt, Sync = CalculoSync.Calcular(lwt == "offline", e.Reportado, e.Deseado) };
    }
}
