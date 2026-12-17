using System;
using System.Collections.Generic;
using System.Linq;

namespace TermicGuard.Datos
{
    /// <summary>Ventana deslizante de lecturas de un nodo, ordenada por fecha y con tope fijo.</summary>
    public sealed class VentanaLecturas
    {
        readonly int maximo;
        readonly List<Lectura> items = new List<Lectura>();

        public VentanaLecturas(int maximo) => this.maximo = Math.Max(1, maximo);

        public IReadOnlyList<Lectura> Items => items;

        /// <summary>Lectura MQTT. Una repetida (mismo arranque y seq) se ignora, como hace el filtro del Edge.</summary>
        public void Agregar(Lectura lectura)
        {
            if (lectura.Seq.HasValue && items.Any(l => l.Seq == lectura.Seq && l.BootId == lectura.BootId)) return;
            items.Add(lectura);
            Recortar();
        }

        /// <summary>
        /// Precarga REST (ya en orden cronológico). Se queda con lo de REST y añade lo vivo que sea posterior
        /// y no esté ya (mismo seq), porque la fecha MQTT es la de recepción y no coincide con la del servidor.
        /// </summary>
        public void Fusionar(IReadOnlyList<Lectura> historicas)
        {
            var base_ = historicas.Where(l => l.Fecha.HasValue).OrderBy(l => l.Fecha.Value).ToList();
            if (base_.Count == 0) return;
            var ultima = base_[base_.Count - 1].Fecha.Value;
            var seqs = new HashSet<long>(base_.Where(l => l.Seq.HasValue).Select(l => l.Seq.Value));
            base_.AddRange(items.Where(l => l.Fecha > ultima && !(l.Seq.HasValue && seqs.Contains(l.Seq.Value))));
            items.Clear();
            items.AddRange(base_);
            Recortar();
        }

        void Recortar()
        {
            if (items.Count > maximo) items.RemoveRange(0, items.Count - maximo);
        }
    }
}
