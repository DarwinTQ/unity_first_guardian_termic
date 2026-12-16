using System;
using System.Globalization;
using TermicGuard.Datos;
using UnityEngine;

namespace TermicGuard.UI
{
    /// <summary>
    /// Colores de estado (reservados: nunca se usan como serie de datos) y de series.
    /// DIVERGED usa magenta para no confundirse con el rojo del calor.
    /// </summary>
    public static class Paleta
    {
        public static readonly Color Synced = new Color(0.20f, 0.80f, 0.35f);
        public static readonly Color Pending = new Color(1.00f, 0.70f, 0.10f);
        public static readonly Color Diverged = new Color(0.95f, 0.15f, 0.65f);
        public static readonly Color Offline = new Color(0.45f, 0.47f, 0.50f);

        // Series de la gráfica (fuera de la familia de estados).
        public static readonly Color SerieT1 = new Color(0.30f, 0.60f, 1.00f);
        public static readonly Color SerieT2 = new Color(0.65f, 0.50f, 1.00f);
        public static readonly Color Alarma = new Color(1.00f, 0.30f, 0.20f);

        public static readonly Color Texto = new Color(0.88f, 0.90f, 0.93f);
        public static readonly Color TextoTenue = new Color(0.60f, 0.64f, 0.70f);
        public static readonly Color Fondo = new Color(0.035f, 0.05f, 0.075f, 0.86f);
        public static readonly Color Borde = new Color(0.30f, 0.70f, 0.95f, 0.28f);
        public static readonly Color Acento = new Color(0.10f, 0.82f, 1.00f);
        public static readonly Color FondoEscena = new Color(0.02f, 0.026f, 0.036f);

        static readonly Gradient Calor = new Gradient
        {
            colorKeys = new[]
            {
                new GradientColorKey(new Color(0.15f, 0.45f, 1.00f), 0.0f),   // 32 °C
                new GradientColorKey(new Color(0.55f, 0.85f, 1.00f), 0.4f),   // 36 °C
                new GradientColorKey(new Color(1.00f, 0.85f, 0.25f), 0.6f),   // 38 °C
                new GradientColorKey(new Color(1.00f, 0.45f, 0.05f), 0.8f),   // 40 °C (umbral)
                new GradientColorKey(new Color(1.00f, 0.08f, 0.05f), 1.0f),   // 42 °C
            },
        };

        public static Color ColorTemperatura(float c) => Calor.Evaluate(Mathf.InverseLerp(32f, 42f, c));

        public static Color ColorSync(SyncStatus s) => s switch
        {
            SyncStatus.SYNCED => Synced,
            SyncStatus.PENDING => Pending,
            SyncStatus.DIVERGED => Diverged,
            _ => Offline,
        };

        public static Color ColorVisual(EstadoVisual v) => v switch
        {
            EstadoVisual.Activo => Synced,
            EstadoVisual.SinSenal => Pending,
            _ => Offline,
        };

        public static string TextoVisual(EstadoVisual v) => v switch
        {
            EstadoVisual.Activo => "activo",
            EstadoVisual.SinSenal => "sin señal",
            _ => "offline",
        };

        public static string Hex(Color c) => "#" + ColorUtility.ToHtmlStringRGB(c);
        public static string Pintar(string texto, Color c) => $"<color={Hex(c)}>{texto}</color>";

        public static string Temp(float? t) => t.HasValue ? $"{t.Value:0.0} °C" : "—";

        public static string Hace(DateTime? utc, DateTime ahoraUtc)
        {
            if (!utc.HasValue) return "sin lecturas";
            var s = Math.Max(0, (ahoraUtc - utc.Value).TotalSeconds);
            return s < 120 ? $"hace {s:0} s" : s < 7200 ? $"hace {s / 60:0} min" : $"hace {s / 3600:0} h";
        }

        /// <summary>Fecha del backend (ISO UTC o epoch) a hora local, solo para mostrar.</summary>
        public static string HoraLocal(string valor)
        {
            if (string.IsNullOrEmpty(valor)) return "—";
            if (double.TryParse(valor, NumberStyles.Float, CultureInfo.InvariantCulture, out var num))
            {
                var utc = num > 1e11 ? DateTime.UnixEpoch.AddMilliseconds(num) : DateTime.UnixEpoch.AddSeconds(num);
                return utc.ToLocalTime().ToString("HH:mm:ss");
            }
            return DateTime.TryParse(valor, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var fecha)
                ? fecha.ToLocalTime().ToString("HH:mm:ss")
                : valor;
        }
    }
}
