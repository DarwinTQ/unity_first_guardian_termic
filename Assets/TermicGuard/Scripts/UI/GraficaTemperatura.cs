using System;
using System.Collections.Generic;
using TermicGuard.Datos;
using UnityEngine;

namespace TermicGuard.UI
{
    /// <summary>
    /// Mini gráfica T1/T2 dibujada en una textura. Eje X anclado a "ahora": si el nodo muere,
    /// el hueco a la derecha crece. Un salto mayor que <see cref="HuecoS"/> corta la línea.
    /// </summary>
    public sealed class GraficaTemperatura
    {
        const float TMin = 30f, TMax = 44f;
        const double HuecoS = 20;

        public readonly Texture2D Textura;
        readonly int ancho, alto;
        readonly Color32[] px;

        static readonly Color32 Fondo = new Color32(7, 11, 17, 255);
        static readonly Color32 Rejilla = new Color32(24, 34, 48, 255);

        public GraficaTemperatura(int ancho, int alto)
        {
            this.ancho = ancho;
            this.alto = alto;
            px = new Color32[ancho * alto];
            Textura = new Texture2D(ancho, alto, TextureFormat.RGBA32, false) { filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp };
        }

        public void Dibujar(IReadOnlyList<Lectura> lecturas, DateTime ahoraUtc, double ventanaS, float umbral)
        {
            Array.Fill(px, Fondo);
            for (var t = 32; t <= 42; t += 2) Horizontal(Y(t), Rejilla);
            for (var s = 60; s < ventanaS; s += 60) Vertical(X(ahoraUtc.AddSeconds(-s), ahoraUtc, ventanaS), Rejilla);
            Horizontal(Y(umbral), Paleta.Alarma);

            Serie(lecturas, ahoraUtc, ventanaS, l => l.Sensor1, Paleta.SerieT1);
            Serie(lecturas, ahoraUtc, ventanaS, l => l.Sensor2, Paleta.SerieT2);

            Textura.SetPixels32(px);
            Textura.Apply(false);
        }

        void Serie(IReadOnlyList<Lectura> lecturas, DateTime ahora, double ventanaS, Func<Lectura, float?> valor, Color32 color)
        {
            DateTime? fechaPrev = null;
            int xPrev = 0, yPrev = 0;
            foreach (var l in lecturas)
            {
                var v = valor(l);
                if (!l.Fecha.HasValue || !v.HasValue || (ahora - l.Fecha.Value).TotalSeconds > ventanaS) continue;
                int x = X(l.Fecha.Value, ahora, ventanaS), y = Y(v.Value);
                if (fechaPrev.HasValue && (l.Fecha.Value - fechaPrev.Value).TotalSeconds <= HuecoS) Linea(xPrev, yPrev, x, y, color);
                else Punto(x, y, color);
                fechaPrev = l.Fecha;
                xPrev = x;
                yPrev = y;
            }
        }

        int X(DateTime f, DateTime ahora, double ventanaS) =>
            Mathf.Clamp((int)Math.Round((1 - (ahora - f).TotalSeconds / ventanaS) * (ancho - 1)), 0, ancho - 1);

        int Y(float t) => Mathf.Clamp(Mathf.RoundToInt(Mathf.InverseLerp(TMin, TMax, t) * (alto - 1)), 0, alto - 1);

        void Horizontal(int y, Color32 c) { for (var x = 0; x < ancho; x++) px[y * ancho + x] = c; }
        void Vertical(int x, Color32 c) { for (var y = 0; y < alto; y++) px[y * ancho + x] = c; }

        void Punto(int x, int y, Color32 c)
        {
            for (var dy = -1; dy <= 1; dy++)
            for (var dx = -1; dx <= 1; dx++)
            {
                int px_ = x + dx, py = y + dy;
                if (px_ >= 0 && px_ < ancho && py >= 0 && py < alto) px[py * ancho + px_] = c;
            }
        }

        void Linea(int x0, int y0, int x1, int y1, Color32 c)
        {
            int dx = Math.Abs(x1 - x0), sx = x0 < x1 ? 1 : -1, dy = -Math.Abs(y1 - y0), sy = y0 < y1 ? 1 : -1, err = dx + dy;
            while (true)
            {
                Punto(x0, y0, c);
                if (x0 == x1 && y0 == y1) return;
                var e2 = 2 * err;
                if (e2 >= dy) { err += dy; x0 += sx; }
                if (e2 <= dx) { err += dx; y0 += sy; }
            }
        }
    }
}
