using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;
using TermicGuard.Datos;

namespace TermicGuard.Servicios
{
    /// <summary>
    /// Cliente de la API FastAPI. Solo lectura, salvo PUT /twins/{nodo}/desired (única vía de escritura).
    /// HttpClient en vez de UnityWebRequest: no depende de la opción "Allow downloads over HTTP".
    /// Parsea fuera del hilo principal; quien hace await desde Unity vuelve al hilo principal.
    /// </summary>
    public sealed class ApiRest : IDisposable
    {
        readonly HttpClient http;

        public ApiRest(string urlBase, TimeSpan timeout)
        {
            http = new HttpClient { BaseAddress = new Uri(urlBase), Timeout = timeout };
        }

        async Task<string> Get(string ruta)
        {
            using var r = await http.GetAsync(ruta).ConfigureAwait(false);
            r.EnsureSuccessStatusCode();
            return await r.Content.ReadAsStringAsync().ConfigureAwait(false);
        }

        static string N(string nodo) => Uri.EscapeDataString(nodo);

        public async Task<List<TwinNodo>> Twins() =>
            JsonTG.LeerLista<TwinNodo>(await Get("/twins").ConfigureAwait(false));

        public async Task<TwinNodo> Twin(string nodo) =>
            JsonTG.Leer<TwinNodo>(await Get($"/twins/{N(nodo)}").ConfigureAwait(false));

        public async Task<List<Dispositivo>> Dispositivos() =>
            JsonTG.LeerLista<Dispositivo>(await Get("/dispositivos").ConfigureAwait(false));

        /// <summary>Devuelve las lecturas en orden cronológico (la API las da más reciente primero).</summary>
        public async Task<List<Lectura>> Lecturas(string nodo, int limite)
        {
            var lista = JsonTG.LeerLista<Lectura>(await Get($"/lecturas?limite={limite}&dispositivo={N(nodo)}").ConfigureAwait(false));
            lista.Reverse();
            return lista;
        }

        public async Task<List<Comando>> Historial(string nodo, int limite) =>
            JsonTG.LeerLista<Comando>(await Get($"/twins/{N(nodo)}/historial?limite={limite}").ConfigureAwait(false));

        public async Task<MetricasTwin> MetricasTwin() =>
            JsonTG.Leer<MetricasTwin>(await Get("/metricas/twin").ConfigureAwait(false));

        public async Task PonerDeseado(string nodo, bool relay)
        {
            using var cuerpo = new StringContent(relay ? "{\"relay\":true}" : "{\"relay\":false}", Encoding.UTF8, "application/json");
            using var r = await http.PutAsync($"/twins/{N(nodo)}/desired", cuerpo).ConfigureAwait(false);
            r.EnsureSuccessStatusCode();
        }

        /// <summary>GET / cronometrado. null = sonda fallida (cuenta como muestra, no se descarta).</summary>
        public async Task<double?> MedirLatencia()
        {
            var reloj = Stopwatch.StartNew();
            try
            {
                await Get("/").ConfigureAwait(false);
                return reloj.Elapsed.TotalMilliseconds;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public void Dispose() => http.Dispose();
    }
}
