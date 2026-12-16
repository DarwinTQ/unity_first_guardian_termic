using System;
using TermicGuard.Datos;

namespace TermicGuard.Twin
{
    /// <summary>Réplica exacta de la regla sync_status del backend y de la regla de nodo "activo".</summary>
    public static class CalculoSync
    {
        public static SyncStatus Calcular(bool nodoCaido, EstadoReportado reportado, EstadoDeseado deseado)
        {
            if (nodoCaido) return SyncStatus.OFFLINE;
            if (deseado == null) return reportado == null ? SyncStatus.PENDING : SyncStatus.SYNCED;
            if (reportado == null || reportado.Version < deseado.Version) return SyncStatus.PENDING;
            // DIVERGED: ganó la regla local de seguridad (origen "local").
            return reportado.Relay == deseado.Relay ? SyncStatus.SYNCED : SyncStatus.DIVERGED;
        }

        /// <summary>Activo = LWT online Y lectura en los últimos <paramref name="ventanaS"/> segundos.</summary>
        public static EstadoVisual Visual(string lwt, DateTime? ultimaLecturaUtc, DateTime ahoraUtc, double ventanaS)
        {
            if (lwt == "offline") return EstadoVisual.Offline;
            var reciente = ultimaLecturaUtc.HasValue && (ahoraUtc - ultimaLecturaUtc.Value).TotalSeconds < ventanaS;
            return lwt == "online" && reciente ? EstadoVisual.Activo : EstadoVisual.SinSenal;
        }
    }
}
