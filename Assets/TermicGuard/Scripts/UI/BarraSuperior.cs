using System.Linq;
using TermicGuard.Twin;
using TMPro;
using UnityEngine;

namespace TermicGuard.UI
{
    /// <summary>Estado de la API (con latencia de GET /) y del broker, más el aviso de modo degradado.</summary>
    public sealed class BarraSuperior : MonoBehaviour
    {
        ControladorPlanta planta;
        TextMeshProUGUI texto, aviso;
        GameObject cajaAviso;
        float proximo;

        public static BarraSuperior Crear(Transform canvas, ControladorPlanta planta)
        {
            var fondo = Ui.Panel("BarraSuperior", canvas);
            Ui.Anclar(fondo.rectTransform, new Vector2(0, 1), Vector2.one, new Vector2(16, -66), new Vector2(-16, -14));
            var b = fondo.gameObject.AddComponent<BarraSuperior>();
            b.planta = planta;

            b.texto = Ui.Texto(fondo.transform, 19);
            b.texto.alignment = TextAlignmentOptions.MidlineLeft;
            Ui.Anclar(b.texto.rectTransform, Vector2.zero, Vector2.one, new Vector2(20, 0), new Vector2(-20, 0));

            var caja = Ui.Caja("Aviso", canvas, new Color(0.40f, 0.10f, 0.06f, 0.90f));
            caja.gameObject.AddComponent<UnityEngine.UI.Outline>().effectColor = new Color(1f, 0.4f, 0.25f, 0.5f);
            Ui.Anclar(caja.rectTransform, new Vector2(0.5f, 1), new Vector2(0.5f, 1), new Vector2(-470, -112), new Vector2(470, -76));
            b.aviso = Ui.Texto(caja.transform, 17);
            b.aviso.alignment = TextAlignmentOptions.Center;
            Ui.Anclar(b.aviso.rectTransform, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            b.cajaAviso = caja.gameObject;
            return b;
        }

        void Update()
        {
            if (Time.unscaledTime < proximo) return;
            proximo = Time.unscaledTime + 0.25f;

            var muestras = planta.Latencias;
            var ok = muestras.Where(m => m.HasValue).Select(m => m.Value).ToList();
            var fallos = muestras.Count - ok.Count;
            var ultima = muestras.LastOrDefault();
            string api = planta.ApiDisponible switch
            {
                null => Paleta.Pintar("● comprobando…", Paleta.Pending),
                true => Paleta.Pintar("● OK", Paleta.Synced) + $" {ultima:0} ms",
                false => Paleta.Pintar("● caída", Paleta.Diverged),
            };
            var stats = muestras.Count == 0
                ? ""
                : Paleta.Pintar($"  (media {(ok.Count > 0 ? ok.Average() : 0):0} ms · fallos {fallos}/{muestras.Count})", Paleta.TextoTenue);

            var mqtt = planta.Mqtt;
            var broker = mqtt.Conectado
                ? Paleta.Pintar("● conectado", Paleta.Synced) + $" {mqtt.Transporte}"
                : Paleta.Pintar("● desconectado", Paleta.Diverged);
            var edge = planta.Registro.EdgeVivo(System.DateTime.UtcNow)
                ? Paleta.Pintar("● activo", Paleta.Synced)
                : Paleta.Pintar("● sin señal", Paleta.Diverged);

            var sep = Paleta.Pintar("   │   ", Paleta.Borde);
            string Rotulo(string s) => Paleta.Pintar($"<size=80%>{s}</size>", Paleta.TextoTenue);
            texto.text =
                $"{Paleta.Pintar("■", Paleta.Acento)} <b><cspace=2>TERMICGUARD</cspace></b> {Rotulo("DIGITAL TWIN · DATA CENTER")}{sep}" +
                $"{Rotulo("API")} {api}{stats}{sep}{Rotulo("BROKER")} {broker}{sep}" +
                $"{Rotulo("EDGE")} {edge}{sep}{Rotulo("NODOS")} <b>{planta.Registro.Cantidad}</b>{sep}" +
                Paleta.Pintar(planta.Ajustes.host, Paleta.TextoTenue);

            // Modo degradado: cada camino cae por separado y la escena sigue.
            var apiCaida = planta.ApiDisponible == false;
            var mqttCaido = !mqtt.Conectado;
            cajaAviso.SetActive(apiCaida || mqttCaido);
            aviso.text = apiCaida && mqttCaido ? "Sin API ni broker: se muestra el último estado conocido."
                : apiCaida ? "API no disponible: la escena sigue en vivo por MQTT; los comandos fallarán hasta que vuelva."
                : mqttCaido ? $"Broker MQTT no disponible ({mqtt.UltimoError}): datos por REST cada {planta.Ajustes.intervaloRestS:0} s."
                : "";
        }
    }
}
