using System;
using TermicGuard.Datos;
using TermicGuard.Twin;
using TMPro;
using UnityEngine;

namespace TermicGuard.UI
{
    /// <summary>Resiliencia en vivo: enlace Edge→backend, buffer, ahorro de tráfico, duplicados y T_conv. Solo lectura.</summary>
    public sealed class PanelEdge : MonoBehaviour
    {
        ControladorPlanta planta;
        TextMeshProUGUI texto;
        float proximo;

        public static void Crear(Transform canvas, ControladorPlanta planta)
        {
            var fondo = Ui.Panel("PanelEdge", canvas);
            fondo.raycastTarget = false; // no tiene controles: deja pasar el arrastre de la cámara
            Ui.Anclar(fondo.rectTransform, new Vector2(0, 1), new Vector2(0, 1), new Vector2(16, -378), new Vector2(356, -82));
            var p = fondo.gameObject.AddComponent<PanelEdge>();
            p.planta = planta;
            p.texto = Ui.Texto(fondo.transform, 17);
            Ui.Anclar(p.texto.rectTransform, Vector2.zero, Vector2.one, new Vector2(20, 12), new Vector2(-16, -14));
        }

        void Update()
        {
            if (Time.unscaledTime < proximo) return;
            proximo = Time.unscaledTime + 0.25f;
            texto.text = Paleta.Pintar("<size=80%><cspace=2>EDGE · RESILIENCIA</cspace></size><nobr>\n", Paleta.Acento) +
                         Describir(planta.Registro.Edge, planta.Registro.EdgeVivo(DateTime.UtcNow), planta.Convergencia);
        }

        static string Describir(EstadoEdge e, bool vivo, MetricasTwin m)
        {
            string Fila(string rotulo, string valor) => $"{Paleta.Pintar(rotulo, Paleta.TextoTenue)}<pos=48%>{valor}\n";
            var conv = m?.P50 == null ? "—" : $"{m.P50:0} / {m.P95:0} ms";
            if (e == null) return "Esperando al Edge…\n" + Fila("T_conv p50/p95", conv);

            var enlace = !vivo ? Paleta.Pintar("● Edge sin señal", Paleta.Diverged)
                : e.BackendOk ? Paleta.Pintar("● en línea", Paleta.Synced)
                : Paleta.Pintar("● caído", Paleta.Pending);
            var buffer = e.BufferPendientes > 0 ? Paleta.Pintar($"<b>{e.BufferPendientes}</b>", Paleta.Pending) : "0";
            return Fila("Enlace backend", enlace)
                 + Fila("Buffer", $"{buffer} eventos" + (e.BufferDescartados > 0 ? Paleta.Pintar($" · {e.BufferDescartados} perdidos", Paleta.Alarma) : ""))
                 + Fila("Tráfico ahorrado", e.RTrafico.HasValue ? $"<b>{e.RTrafico.Value * 100:0.0} %</b>" : "—")
                 + Fila("Nodos → WAN", $"{e.BytesCrudos / 1024f:0.0} → {e.BytesEnviados / 1024f:0.0} KB")
                 + Fila("Duplicados", e.DuplicadosFiltrados.ToString())
                 + Fila("Alarmas", e.Alarmas.ToString())
                 + Fila("Cmd en espera", e.CmdPendientes.ToString())
                 + Fila("Modo / regla en", $"{e.Modo} / {e.ReglaEn}")
                 + Fila("T_conv p50/p95", conv);
        }
    }
}
