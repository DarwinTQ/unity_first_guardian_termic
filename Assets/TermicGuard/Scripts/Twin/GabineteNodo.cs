using System;
using TermicGuard.Datos;
using TermicGuard.UI;
using TMPro;
using UnityEngine;

namespace TermicGuard.Twin
{
    /// <summary>
    /// Vista 3D de un nodo: rack de servidores con un vecino pasivo a cada lado (la fila se ve continua),
    /// bandeja de cables y baldosa perforada del pasillo frío. Construido con primitivas; solo lee del
    /// RegistroNodos e interpola a 60 fps hacia el último valor conocido. El frente mira hacia -Z.
    /// </summary>
    public sealed class GabineteNodo : MonoBehaviour
    {
        public const float AnchoRack = 0.92f;              // paso entre racks de la fila (0.90 m + junta)
        public const float AnchoModulo = AnchoRack * 3f;   // rack del nodo + un vecino a cada lado
        const float VelVentilador = 900f; // grados/s con el relay encendido
        static readonly Color ColorActividad = new Color(0.45f, 0.75f, 1f); // fuera de la familia de estados
        static readonly float[] Alturas = { 0.09f, 0.09f, 0.18f, 0.27f };   // 1U, 1U, 2U, 3U (estilizado)

        public string Id { get; private set; }
        public Vector3 PosicionObjetivo { get; set; }
        public bool Seleccionado { get; set; }

        ControladorPlanta planta;
        Material matSonda1, matSonda2, matLed, matFranja, matServidores, matSeleccion;
        readonly Material[] matActividad = new Material[2];
        Transform rotor;
        Light luzCalor;
        TextMeshPro etiqueta;
        GameObject anillo;
        float t1Vista = 32f, t2Vista = 32f, velRotor, escala, proximaEtiqueta, semilla;

        public static GabineteNodo Crear(string id, ControladorPlanta planta)
        {
            var go = new GameObject($"Gabinete {id}");
            var g = go.AddComponent<GabineteNodo>();
            g.Id = id;
            g.planta = planta;
            g.Construir();
            return g;
        }

        void Construir()
        {
            var sala = planta.Sala;
            var chasis = planta.Mat(new Color(0.045f, 0.05f, 0.058f), 0.55f, 0.45f);
            var marco = planta.Mat(new Color(0.22f, 0.24f, 0.27f), 0.85f, 0.6f);
            var negro = planta.Mat(new Color(0.02f, 0.02f, 0.025f), 0.3f, 0.3f);
            var galvanizado = planta.Mat(new Color(0.5f, 0.52f, 0.55f), 0.9f, 0.5f);
            var cobre = planta.Mat(new Color(0.08f, 0.2f, 0.5f), 0f, 0.4f);
            var fibra = planta.Mat(new Color(0.85f, 0.78f, 0.2f), 0f, 0.5f);
            matFranja = planta.NuevoMat(Paleta.Pending, 0.2f, 0.6f);
            matSonda1 = planta.NuevoMat(Color.gray, 0.3f, 0.7f);
            matSonda2 = planta.NuevoMat(Color.gray, 0.3f, 0.7f);
            matLed = planta.NuevoMat(Color.gray, 0f, 0.9f);
            matServidores = sala.MatServidores();
            for (var i = 0; i < matActividad.Length; i++) matActividad[i] = planta.NuevoMat(ColorActividad, 0f, 0.9f);
            matSeleccion = planta.NuevoMat(Paleta.Acento, 0f, 0.8f);
            var t = transform;
            var rnd = new System.Random(Hash(Id)); // misma distribución de servidores para el mismo id
            semilla = rnd.Next(1000);

            var col = gameObject.AddComponent<BoxCollider>();
            col.center = new Vector3(0f, 1.2f, -0.05f);
            col.size = new Vector3(AnchoModulo - 0.04f, 2.4f, 1.3f); // toda la fila: bloquea a la persona y selecciona el nodo

            // Fila: vecino pasivo, rack del nodo, vecino pasivo.
            Rack(-AnchoRack, sala.MatServidoresPasivo, false);
            Rack(0f, matServidores, true);
            Rack(AnchoRack, sala.MatServidoresPasivo, false);

            void Rack(float x, Material servidores, bool nodo)
            {
                Pieza(PrimitiveType.Cube, t, new Vector3(x, 1.13f, 0.06f), new Vector3(0.9f, 2.06f, 1.08f), chasis);
                Pieza(PrimitiveType.Cube, t, new Vector3(x, 0.05f, 0f), new Vector3(0.9f, 0.1f, 1.2f), negro);
                Pieza(PrimitiveType.Cube, t, new Vector3(x, 2.22f, 0f), new Vector3(0.9f, 0.08f, 1.2f), chasis);
                foreach (var sx in new[] { -0.425f, 0.425f })
                    Pieza(PrimitiveType.Cube, t, new Vector3(x + sx, 1.13f, -0.57f), new Vector3(0.05f, 2.06f, 0.06f), marco);

                // Servidores apilados; algún panel ciego para que no parezca un patrón repetido.
                var y = 0.14f;
                var tope = nodo ? 1.94f : 2.14f; // el rack del nodo deja hueco para su panel de sondas
                var n = 0;
                while (true)
                {
                    var u = Alturas[rnd.Next(Alturas.Length)];
                    if (y + u > tope) break;
                    var ciego = rnd.Next(7) == 0;
                    Pieza(PrimitiveType.Cube, t, new Vector3(x, y + u / 2f, -0.52f), new Vector3(0.78f, u - 0.008f, 0.08f), ciego ? negro : servidores);
                    if (nodo && !ciego)
                        Pieza(PrimitiveType.Cube, t, new Vector3(x + 0.3f, y + u / 2f, -0.565f), new Vector3(0.02f, 0.02f, 0.01f), matActividad[n++ % matActividad.Length]);
                    y += u;
                }
            }

            // Tiras LED de sync_status: cantos verticales del frente, bajo el techo y en el zócalo.
            foreach (var sx in new[] { -0.452f, 0.452f })
                Pieza(PrimitiveType.Cube, t, new Vector3(sx, 1.13f, -0.6f), new Vector3(0.014f, 2.0f, 0.014f), matFranja);
            Pieza(PrimitiveType.Cube, t, new Vector3(0f, 2.172f, -0.606f), new Vector3(0.88f, 0.014f, 0.014f), matFranja);
            Pieza(PrimitiveType.Cube, t, new Vector3(0f, 0.085f, -0.606f), new Vector3(0.88f, 0.02f, 0.012f), matFranja);

            // Panel de monitorización: sondas T1/T2 y LED de estado.
            Pieza(PrimitiveType.Cube, t, new Vector3(0f, 2.05f, -0.56f), new Vector3(0.78f, 0.17f, 0.02f), negro);
            foreach (var (x, m) in new[] { (-0.24f, matSonda1), (0.24f, matSonda2) })
            {
                Pieza(PrimitiveType.Cylinder, t, new Vector3(x, 2.05f, -0.572f), new Vector3(0.15f, 0.006f, 0.15f), marco, new Vector3(90f, 0f, 0f));
                Pieza(PrimitiveType.Cylinder, t, new Vector3(x, 2.05f, -0.585f), new Vector3(0.12f, 0.012f, 0.12f), m, new Vector3(90f, 0f, 0f));
            }
            Pieza(PrimitiveType.Sphere, t, new Vector3(0f, 2.05f, -0.575f), Vector3.one * 0.06f, matLed);

            // Ventilador de techo: aro + carcasa + rotor de 4 aspas.
            Pieza(PrimitiveType.Cylinder, t, new Vector3(0f, 2.265f, -0.15f), new Vector3(0.62f, 0.006f, 0.62f), marco);
            Pieza(PrimitiveType.Cylinder, t, new Vector3(0f, 2.272f, -0.15f), new Vector3(0.56f, 0.008f, 0.56f), negro);
            rotor = new GameObject("Rotor").transform;
            rotor.SetParent(t, false);
            rotor.localPosition = new Vector3(0f, 2.29f, -0.15f);
            Pieza(PrimitiveType.Cylinder, rotor, Vector3.zero, new Vector3(0.1f, 0.02f, 0.1f), marco);
            for (var i = 0; i < 4; i++)
            {
                var aspa = Pieza(PrimitiveType.Cube, rotor, Vector3.zero, new Vector3(0.24f, 0.01f, 0.07f), marco);
                aspa.localRotation = Quaternion.Euler(0f, i * 90f, 12f);
                aspa.localPosition = aspa.localRotation * new Vector3(0.14f, 0f, 0f);
            }

            // Bandeja de cables sobre la fila (los módulos contiguos forman una bandeja continua) y bajantes.
            Pieza(PrimitiveType.Cube, t, new Vector3(0f, 2.8f, 0.3f), new Vector3(AnchoModulo, 0.012f, 0.34f), galvanizado);
            foreach (var z in new[] { 0.13f, 0.47f })
                Pieza(PrimitiveType.Cube, t, new Vector3(0f, 2.84f, z), new Vector3(AnchoModulo, 0.07f, 0.012f), galvanizado);
            Pieza(PrimitiveType.Cylinder, t, new Vector3(0f, 2.85f, 0.25f), new Vector3(0.09f, AnchoModulo / 2f, 0.09f), cobre, new Vector3(0f, 0f, 90f));
            Pieza(PrimitiveType.Cylinder, t, new Vector3(0f, 2.835f, 0.4f), new Vector3(0.045f, AnchoModulo / 2f, 0.045f), fibra, new Vector3(0f, 0f, 90f));
            foreach (var x in new[] { -AnchoRack, 0f, AnchoRack })
                Pieza(PrimitiveType.Cylinder, t, new Vector3(x, 2.53f, 0.3f), new Vector3(0.05f, 0.27f, 0.05f), negro);

            // Pasillo frío: baldosas perforadas delante de la fila.
            Pieza(PrimitiveType.Cube, t, new Vector3(0f, 0.006f, -0.95f), new Vector3(AnchoModulo, 0.012f, 0.6f), sala.MatRejilla);

            // Brillo de calor (> umbral).
            luzCalor = new GameObject("LuzCalor", typeof(Light)).GetComponent<Light>();
            luzCalor.transform.SetParent(t, false);
            luzCalor.transform.localPosition = new Vector3(0f, 1.6f, -1.1f);
            luzCalor.type = LightType.Point;
            luzCalor.color = new Color(1f, 0.35f, 0.08f);
            luzCalor.range = 3.5f;
            luzCalor.intensity = 0f;

            // Selección: marco luminoso en el pasillo frío + foco cenital sobre el rack.
            anillo = new GameObject("Seleccion");
            var a = anillo.transform;
            a.SetParent(t, false);
            foreach (var z in new[] { -1.27f, -0.67f })
                Pieza(PrimitiveType.Cube, a, new Vector3(0f, 0.016f, z), new Vector3(0.98f, 0.01f, 0.04f), matSeleccion);
            foreach (var sx in new[] { -0.47f, 0.47f })
                Pieza(PrimitiveType.Cube, a, new Vector3(sx, 0.016f, -0.97f), new Vector3(0.04f, 0.01f, 0.64f), matSeleccion);
            var foco = new GameObject("Foco", typeof(Light)).GetComponent<Light>();
            foco.transform.SetParent(a, false);
            foco.transform.localPosition = new Vector3(0f, 3.7f, -1.7f);
            foco.transform.localRotation = Quaternion.LookRotation(new Vector3(0f, 1.1f, -0.5f) - foco.transform.localPosition);
            foco.type = LightType.Spot;
            foco.spotAngle = 48f;
            foco.range = 7f;
            foco.intensity = 5f;
            foco.color = new Color(0.75f, 0.92f, 1f);
            anillo.SetActive(false);

            // Etiqueta flotante (por encima de la bandeja).
            etiqueta = new GameObject("Etiqueta").AddComponent<TextMeshPro>();
            etiqueta.transform.SetParent(t, false);
            etiqueta.transform.localPosition = new Vector3(0f, 3.3f, 0f);
            etiqueta.rectTransform.sizeDelta = new Vector2(4f, 1.4f);
            etiqueta.fontSize = 2.1f;
            etiqueta.alignment = TextAlignmentOptions.Bottom;
            etiqueta.color = Paleta.Texto;

            transform.localScale = Vector3.zero;
        }

        static int Hash(string s)
        {
            var h = 17;
            foreach (var c in s) h = h * 31 + c;
            return h;
        }

        /// <summary>Primitiva sin collider (solo el BoxCollider de la raíz del gabinete recibe clics).</summary>
        internal static Transform Pieza(PrimitiveType tipo, Transform padre, Vector3 pos, Vector3 esc, Material m, Vector3 rot = default)
        {
            var go = GameObject.CreatePrimitive(tipo);
            Destroy(go.GetComponent<Collider>());
            go.transform.SetParent(padre, false);
            go.transform.localPosition = pos;
            go.transform.localRotation = Quaternion.Euler(rot);
            go.transform.localScale = esc;
            go.GetComponent<Renderer>().sharedMaterial = m;
            return go.transform;
        }

        void Update()
        {
            var e = planta.Registro.Obtener(Id);
            if (e == null) return;
            var dt = Time.deltaTime;
            var ahora = DateTime.UtcNow;
            var visual = planta.Registro.Visual(e, ahora);
            var umbral = planta.Ajustes.umbralAlarmaC;

            // Posición en la rejilla y aparición.
            transform.localPosition = Vector3.Lerp(transform.localPosition, PosicionObjetivo, 1f - Mathf.Exp(-6f * dt));
            escala = Mathf.MoveTowards(escala, 1f, dt * 2.5f);
            transform.localScale = Vector3.one * Mathf.SmoothStep(0f, 1f, escala);

            // Temperaturas interpoladas hacia la última lectura.
            var k = 1f - Mathf.Exp(-4f * dt);
            if (e.T1.HasValue) t1Vista = Mathf.Lerp(t1Vista, e.T1.Value, k);
            if (e.T2.HasValue) t2Vista = Mathf.Lerp(t2Vista, e.T2.Value, k);
            var pulso = 0.5f + 0.5f * Mathf.Sin(Time.time * 6f);
            PintarSonda(matSonda1, e.T1.HasValue, t1Vista, umbral, pulso);
            PintarSonda(matSonda2, e.T2.HasValue, t2Vista, umbral, pulso);

            var caliente = (e.T1 > umbral || e.T2 > umbral) && visual != EstadoVisual.Offline;
            luzCalor.intensity = Mathf.Lerp(luzCalor.intensity, caliente ? 2f + 2.5f * pulso : 0f, k * 2f);

            // Ventilador: gira solo si reported.relay = true.
            var objetivoRotor = e.Reportado?.Relay == true ? VelVentilador : 0f;
            velRotor = Mathf.Lerp(velRotor, objetivoRotor, 1f - Mathf.Exp(-1.5f * dt));
            rotor.Rotate(0f, velRotor * dt, 0f, Space.Self);

            // LED: activo fijo, sin señal parpadea, offline apagado.
            var cLed = Paleta.ColorVisual(visual);
            var brillo = visual switch
            {
                EstadoVisual.Activo => 3f,
                EstadoVisual.SinSenal => Mathf.Repeat(Time.time, 1f) < 0.5f ? 3f : 0.2f,
                _ => 0.1f,
            };
            matLed.SetColor("_BaseColor", cLed);
            matLed.SetColor("_EmissionColor", cLed * brillo);

            var cSync = Paleta.ColorSync(e.Sync);
            matFranja.SetColor("_BaseColor", cSync);
            matFranja.SetColor("_EmissionColor", cSync * (e.Sync == SyncStatus.PENDING ? 0.6f + 0.8f * pulso : 0.8f));

            // Servidores: frontales apagados si el nodo está offline; LEDs de actividad parpadean con ruido.
            var encendido = visual != EstadoVisual.Offline;
            matServidores.SetColor("_EmissionColor", encendido ? Color.white * 1.6f : Color.black);
            for (var i = 0; i < matActividad.Length; i++)
            {
                var on = encendido && Mathf.PerlinNoise(Time.time * 7f + semilla, i * 13.7f) > 0.55f;
                matActividad[i].SetColor("_EmissionColor", ColorActividad * (on ? 4f : encendido ? 0.25f : 0f));
            }

            anillo.SetActive(Seleccionado);
            if (Seleccionado) matSeleccion.SetColor("_EmissionColor", Paleta.Acento * (1.5f + 1.5f * pulso));

            // Etiqueta: mirando a la cámara; texto refrescado a 5 Hz.
            var cam = Camera.main;
            if (cam != null) etiqueta.transform.rotation = cam.transform.rotation;
            if (Time.unscaledTime >= proximaEtiqueta)
            {
                proximaEtiqueta = Time.unscaledTime + 0.2f;
                etiqueta.text =
                    $"<b><noparse>{Id}</noparse></b>  {Paleta.Pintar("●", cLed)} <size=75%>{Paleta.TextoVisual(visual)}</size>\n" +
                    $"<size=85%>T1 {Temp(e.T1, umbral)}   T2 {Temp(e.T2, umbral)}</size>\n" +
                    $"<size=75%>{Paleta.Hace(e.UltimaLecturaUtc, ahora)} · {Paleta.Pintar(e.Sync.ToString(), cSync)}</size>";
            }
        }

        static string Temp(float? t, float umbral) =>
            t > umbral ? Paleta.Pintar(Paleta.Temp(t), Paleta.Alarma) : Paleta.Temp(t);

        static void PintarSonda(Material m, bool hay, float t, float umbral, float pulso)
        {
            var c = hay ? Paleta.ColorTemperatura(t) : new Color(0.3f, 0.3f, 0.32f);
            m.SetColor("_BaseColor", c);
            m.SetColor("_EmissionColor", hay ? c * (t > umbral ? 1.5f + 2f * pulso : 0.6f) : Color.black);
        }

        void OnDestroy()
        {
            Destroy(matSonda1);
            Destroy(matSonda2);
            Destroy(matLed);
            Destroy(matFranja);
            Destroy(matServidores);
            Destroy(matSeleccion);
            foreach (var m in matActividad) Destroy(m);
        }
    }
}
