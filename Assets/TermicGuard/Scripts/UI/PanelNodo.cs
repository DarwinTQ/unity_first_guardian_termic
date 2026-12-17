using System;
using System.Text;
using TermicGuard.Datos;
using TermicGuard.Twin;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace TermicGuard.UI
{
    /// <summary>Panel lateral del nodo seleccionado. Solo lee del estado central; la única acción es el PUT desired.</summary>
    public sealed class PanelNodo : MonoBehaviour
    {
        const double VentanaGraficaS = 600; // 120 lecturas × 5 s

        ControladorPlanta planta;
        TextMeshProUGUI titulo, estado, detalle, mensaje, historial, etiquetaBoton;
        Button boton;
        GraficaTemperatura grafica;
        string nodo;
        float proximo;

        public static PanelNodo Crear(Transform canvas, ControladorPlanta planta)
        {
            var fondo = Ui.Panel("PanelNodo", canvas);
            Ui.Anclar(fondo.rectTransform, new Vector2(1, 0), Vector2.one, new Vector2(-476, 16), new Vector2(-16, -82));
            var lista = fondo.gameObject.AddComponent<VerticalLayoutGroup>();
            lista.padding = new RectOffset(22, 22, 18, 18);
            lista.spacing = 10;
            lista.childControlHeight = lista.childControlWidth = true;
            lista.childForceExpandHeight = false;

            var p = fondo.gameObject.AddComponent<PanelNodo>();
            p.planta = planta;
            var t = fondo.transform;

            var cabecera = Ui.Nuevo("Cabecera", t);
            Ui.Alto(cabecera, 54);
            p.titulo = Ui.Texto(cabecera, 26);
            p.titulo.alignment = TextAlignmentOptions.BottomLeft;
            Ui.Anclar(p.titulo.rectTransform, Vector2.zero, Vector2.one, Vector2.zero, new Vector2(-40, 0));
            var cerrar = Ui.Boton(cabecera, "×", p.Ocultar, out _);
            Ui.Anclar((RectTransform)cerrar.transform, new Vector2(1, 1), Vector2.one, new Vector2(-34, -34), Vector2.zero);

            p.estado = Ui.Texto(t, 19);
            p.detalle = Ui.Texto(t, 17);
            p.boton = Ui.Boton(t, "", p.AlPulsar, out p.etiquetaBoton);
            Ui.Alto(p.boton, 44);
            p.mensaje = Ui.Texto(t, 15);
            p.historial = Ui.Texto(t, 15);

            var leyenda = Ui.Texto(t, 15);
            leyenda.text = $"{Paleta.Pintar("━ T1", Paleta.SerieT1)}   {Paleta.Pintar("━ T2", Paleta.SerieT2)}   " +
                           $"{Paleta.Pintar("━ umbral", Paleta.Alarma)}   " +
                           Paleta.Pintar("30–44 °C · últimos 10 min → ahora", Paleta.TextoTenue);
            p.grafica = new GraficaTemperatura(420, 170);
            var img = Ui.Nuevo("Grafica", t).gameObject.AddComponent<RawImage>();
            img.texture = p.grafica.Textura;
            img.raycastTarget = false;
            Ui.Alto(img, 170);

            fondo.gameObject.SetActive(false);
            return p;
        }

        public void Mostrar(string id)
        {
            nodo = id;
            gameObject.SetActive(true);
            proximo = 0;
        }

        void Ocultar()
        {
            nodo = null;
            gameObject.SetActive(false);
            planta.Deseleccionar();
        }

        void AlPulsar()
        {
            var e = planta.Registro.Obtener(nodo);
            if (e != null) planta.EnviarDeseado(nodo, !RelayActual(e));
        }

        static bool RelayActual(EstadoNodo e) => e.Reportado?.Relay ?? e.Deseado?.Relay ?? false;

        void Update()
        {
            if (nodo == null || Time.unscaledTime < proximo) return;
            proximo = Time.unscaledTime + 0.25f;
            var e = planta.Registro.Obtener(nodo);
            if (e == null) return;
            var ahora = DateTime.UtcNow;
            var visual = planta.Registro.Visual(e, ahora);
            var cSync = Paleta.ColorSync(e.Sync);

            titulo.text = $"{Paleta.Pintar("<size=55%><cspace=3>RACK MONITORIZADO</cspace></size>", Paleta.Acento)}\n<b><noparse>{e.Id}</noparse></b>";
            estado.text =
                $"{Paleta.Pintar("●", Paleta.ColorVisual(visual))} {Paleta.TextoVisual(visual)}   " +
                $"sync {Paleta.Pintar($"<b>{e.Sync}</b>", cSync)}\n" +
                $"T1 {Paleta.Temp(e.T1)}   T2 {Paleta.Temp(e.T2)}   " +
                Paleta.Pintar($"{Paleta.Hace(e.UltimaLecturaUtc, ahora)}{(e.Rssi.HasValue ? $" · RSSI {e.Rssi} dBm" : "")}", Paleta.TextoTenue);

            var r = e.Reportado;
            var d = e.Deseado;
            var sb = new StringBuilder();
            sb.AppendLine($"{Paleta.Pintar("<size=80%><cspace=2>TWIN</cspace></size>", Paleta.Acento)}");
            sb.AppendLine($"<b>Reportado</b>  relay {(r == null ? "—" : r.Relay ? "ON" : "OFF")} · v{r?.Version.ToString() ?? "—"} · origen {r?.Origen ?? "—"}");
            sb.AppendLine($"<b>Deseado</b> <size=85%>(intención)</size>  relay {(d == null ? "—" : d.Relay ? "ON" : "OFF")} · v{d?.Version.ToString() ?? "—"}");
            if (e.Sync == SyncStatus.DIVERGED)
                sb.AppendLine(Paleta.Pintar($"Ganó una regla autónoma (origen {r?.Origen ?? "—"}): el nodo no sigue la intención.", Paleta.Diverged));
            var tconv = e.UltimoComando?.TConvMs;
            sb.Append($"Último T_conv: <b>{(tconv.HasValue ? $"{tconv.Value:0} ms" : "—")}</b>");
            detalle.text = sb.ToString();

            var pendiente = e.Sync == SyncStatus.PENDING;
            boton.interactable = !pendiente && !planta.Enviando;
            etiquetaBoton.text = pendiente ? "Esperando sincronización…"
                : RelayActual(e) ? "Apagar ventilador" : "Encender ventilador";
            mensaje.text = planta.MensajeComando;

            var h = new StringBuilder(Paleta.Pintar("<size=80%><cspace=2>ÚLTIMOS COMANDOS</cspace></size>", Paleta.Acento));
            if (planta.Historial.Count == 0) h.Append(Paleta.Pintar("\n(sin datos)", Paleta.TextoTenue));
            foreach (var c in planta.Historial)
            {
                var id = c.CmdId == null ? "—" : c.CmdId.Length > 8 ? c.CmdId.Substring(0, 8) : c.CmdId;
                var relay = c.Relay.HasValue ? (c.Relay.Value ? " ON " : " OFF") : "";
                h.Append($"\n{Paleta.HoraLocal(c.TComando)}{relay} · <noparse>{id}</noparse> · T_conv {(c.TConvMs.HasValue ? $"{c.TConvMs.Value:0} ms" : "pendiente")}");
            }
            historial.text = h.ToString();

            grafica.Dibujar(planta.Registro.Lecturas(nodo), ahora, VentanaGraficaS, planta.Ajustes.umbralAlarmaC);
        }
    }
}
