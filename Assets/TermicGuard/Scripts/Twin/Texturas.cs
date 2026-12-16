using System;
using UnityEngine;

namespace TermicGuard.Twin
{
    /// <summary>Texturas procedurales (sin assets en disco): se generan una vez por sesión y se comparten.</summary>
    static class Texturas
    {
        static Texture2D baldosa, perforada, perforadaEm, panel, panelEm, servidor, servidorEm;

        static readonly Color32 Junta = new Color32(12, 14, 18, 255);
        static readonly Color32 Negro = new Color32(0, 0, 0, 255);

        /// <summary>Baldosa de suelo técnico de 60 cm (una por repetición).</summary>
        public static Texture2D Baldosa => baldosa ? baldosa : baldosa = Crear(128, 128, (x, y) =>
            x < 2 || y < 2 ? Junta
            : x < 4 || y < 4 ? new Color32(70, 75, 84, 255)
            : Ruido(new Color32(40, 44, 51, 255), x, y));

        /// <summary>Baldosa perforada del pasillo frío; los agujeros brillan en la emisión.</summary>
        public static Texture2D Perforada => perforada ? perforada : perforada = Crear(128, 128, (x, y) =>
            x < 2 || y < 2 ? Junta : Agujero(x, y) ? new Color32(12, 14, 18, 255) : new Color32(78, 85, 96, 255));

        public static Texture2D PerforadaEmision => perforadaEm ? perforadaEm : perforadaEm = Crear(128, 128, (x, y) =>
            x >= 2 && y >= 2 && Agujero(x, y) ? new Color32(255, 255, 255, 255) : Negro);

        /// <summary>Panel de muro (dos paneles por repetición) con franja LED de guía a ~25 cm del suelo.</summary>
        public static Texture2D Panel => panel ? panel : panel = Crear(128, 128, (x, y) =>
            x % 64 < 2 || y < 2 ? Junta
            : Franja(y) ? new Color32(40, 170, 210, 255)
            : Ruido(new Color32(30, 34, 42, 255), 0, y));

        public static Texture2D PanelEmision => panelEm ? panelEm : panelEm = Crear(128, 128, (x, y) =>
            x % 64 >= 2 && Franja(y) ? new Color32(255, 255, 255, 255) : Negro);

        /// <summary>Frontal de servidor 1U: asas, LED de encendido, rejilla de ventilación y 4 bahías de disco.</summary>
        public static Texture2D Servidor => servidor ? servidor : servidor = Crear(256, 32, (x, y) =>
        {
            if (y < 1 || y >= 31) return new Color32(10, 11, 13, 255);
            if (x < 6 || x >= 250) return new Color32(58, 62, 70, 255);
            if (Led(x, y, out var c)) return c;
            if (x >= 18 && x < 150)
                return x % 4 < 2 && y % 4 < 2 && y >= 5 && y < 27 ? new Color32(8, 9, 11, 255) : new Color32(36, 39, 45, 255);
            if (x >= 156 && x < 244)
            {
                var lx = (x - 156) % 22;
                if (lx < 1) return new Color32(12, 13, 15, 255);
                if (y >= 23 && y < 26 && lx >= 3 && lx < 15) return new Color32(72, 77, 86, 255);
                return new Color32(46, 50, 57, 255);
            }
            return new Color32(30, 33, 38, 255);
        });

        public static Texture2D ServidorEmision => servidorEm ? servidorEm : servidorEm = Crear(256, 32, (x, y) =>
            Led(x, y, out var c) ? c : Negro);

        // LED de encendido + uno por bahía; azul/blanco para no chocar con los colores de estado (Paleta).
        static bool Led(int x, int y, out Color32 c)
        {
            c = new Color32(90, 170, 255, 255);
            if (x >= 10 && x < 14 && y >= 14 && y < 18) return true;
            c = new Color32(160, 215, 255, 255);
            return x >= 156 && x < 244 && (x - 156) % 22 >= 17 && (x - 156) % 22 < 20 && y >= 5 && y < 8;
        }

        static bool Agujero(int x, int y)
        {
            float dx = x % 8 - 3.5f, dy = y % 8 - 3.5f;
            return dx * dx + dy * dy < 6.5f;
        }

        static bool Franja(int y) => y >= 7 && y < 10;

        static Color32 Ruido(Color32 c, int x, int y)
        {
            var n = (byte)((x * 7919 + y * 104729) % 5);
            return new Color32((byte)(c.r + n), (byte)(c.g + n), (byte)(c.b + n), 255);
        }

        static Texture2D Crear(int w, int h, Func<int, int, Color32> f)
        {
            var px = new Color32[w * h];
            for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                px[y * w + x] = f(x, y);
            var t = new Texture2D(w, h, TextureFormat.RGBA32, true)
            {
                wrapMode = TextureWrapMode.Repeat,
                filterMode = FilterMode.Trilinear,
                anisoLevel = 8,
            };
            t.SetPixels32(px);
            t.Apply(true, true);
            return t;
        }
    }
}
