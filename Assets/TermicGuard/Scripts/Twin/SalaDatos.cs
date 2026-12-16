using TermicGuard.UI;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;

namespace TermicGuard.Twin
{
    /// <summary>
    /// Sala del centro de datos: suelo técnico, muros con franja LED, techo con luminarias lineales y rótulo.
    /// Muros y techo son quads que miran hacia dentro: desde fuera los descarta el backface culling,
    /// así la cámara orbital ve la sala en corte ("casa de muñecas") sin lógica extra.
    /// </summary>
    public sealed class SalaDatos : MonoBehaviour
    {
        const float Alto = 4.2f, Baldosa = 0.6f, PasoLuces = 2.4f;

        /// <summary>Servidores de los racks vecinos (sin nodo): siempre encendidos.</summary>
        public Material MatServidoresPasivo { get; private set; }
        /// <summary>Baldosa perforada del pasillo frío, con la repetición ajustada a un módulo de 3 racks.</summary>
        public Material MatRejilla { get; private set; }

        ControladorPlanta planta;
        Transform suelo, techo, luces, rotulo;
        readonly Transform[] muros = new Transform[4];
        Material matSuelo, matMuroX, matMuroZ, matLuz;
        Vector2 tam;

        /// <summary>Tamaño actual de la sala (x, z) en metros.</summary>
        public Vector2 Tamano => tam;

        public static SalaDatos Crear(ControladorPlanta planta)
        {
            var s = new GameObject("Sala").AddComponent<SalaDatos>();
            s.planta = planta;
            s.Construir();
            return s;
        }

        /// <summary>Tamaño de la sala (x, z) para una rejilla de racks de <paramref name="ancho"/> × <paramref name="fondo"/> m.</summary>
        public static Vector2 Dimensiones(float ancho, float fondo) =>
            new Vector2(Mathf.Max(14f, ancho + 6f), Mathf.Max(12f, fondo + 7f));

        /// <summary>Material propio de frontales de servidor (el gabinete lo apaga si su nodo cae).</summary>
        public Material MatServidores() =>
            Texturizado(Texturas.Servidor, Texturas.ServidorEmision, Color.white * 1.6f, 0.4f, 0.5f);

        void Construir()
        {
            var t = transform;
            matSuelo = Texturizado(Texturas.Baldosa, null, Color.black, 0.15f, 0.62f);
            suelo = GameObject.CreatePrimitive(PrimitiveType.Plane).transform; // conserva su collider: "Suelo" = clic en vacío
            suelo.name = "Suelo";
            suelo.SetParent(t, false);
            suelo.GetComponent<Renderer>().sharedMaterial = matSuelo;

            matMuroX = Texturizado(Texturas.Panel, Texturas.PanelEmision, Paleta.Acento * 1.8f, 0.3f, 0.35f);
            matMuroZ = new Material(matMuroX);
            var giros = new[] { 0f, 180f, 90f, -90f }; // norte, sur, este, oeste: todos miran al centro
            for (var i = 0; i < 4; i++)
                muros[i] = SinSombra(GabineteNodo.Pieza(PrimitiveType.Quad, t, Vector3.zero, Vector3.one,
                    i < 2 ? matMuroX : matMuroZ, new Vector3(0f, giros[i], 0f)));
            foreach (var m in muros)
            {
                // Muro sólido de 1 m hacia fuera (escala con el quad); capa Ignore Raycast para no tapar los clics desde la vista orbital.
                m.gameObject.layer = 2;
                var caja = m.gameObject.AddComponent<BoxCollider>();
                caja.center = new Vector3(0f, 0f, 0.5f);
                caja.size = Vector3.one;
            }

            techo = SinSombra(GabineteNodo.Pieza(PrimitiveType.Quad, t, Vector3.zero, Vector3.one,
                planta.Mat(new Color(0.05f, 0.06f, 0.075f), 0.2f, 0.3f), new Vector3(-90f, 0f, 0f)));
            luces = new GameObject("Luminarias").transform;
            luces.SetParent(t, false);
            matLuz = planta.NuevoMat(new Color(0.9f, 0.95f, 1f), 0f, 0.5f);
            matLuz.SetColor("_EmissionColor", new Color(0.85f, 0.93f, 1f) * 4f);

            MatRejilla = Texturizado(Texturas.Perforada, Texturas.PerforadaEmision, new Color(0.1f, 0.55f, 0.95f) * 0.9f, 0.5f, 0.55f);
            MatRejilla.SetTextureScale("_BaseMap", new Vector2(GabineteNodo.AnchoModulo / Baldosa, 1f));
            MatServidoresPasivo = MatServidores();

            var texto = new GameObject("Rotulo").AddComponent<TextMeshPro>();
            texto.transform.SetParent(t, false);
            texto.rectTransform.sizeDelta = new Vector2(24f, 2f);
            texto.alignment = TextAlignmentOptions.Center;
            texto.fontSize = 9f;
            texto.characterSpacing = 14f;
            texto.color = new Color(Paleta.Acento.r, Paleta.Acento.g, Paleta.Acento.b, 0.55f);
            texto.text = $"<b>TERMICGUARD</b>  {Paleta.Pintar("│", Paleta.TextoTenue)}  SALA DC-01";
            rotulo = texto.transform;

            Ajustar(0f, 0f);
        }

        public void Ajustar(float ancho, float fondo)
        {
            tam = Dimensiones(ancho, fondo);
            float w = tam.x, d = tam.y;
            suelo.localScale = new Vector3(w / 10f, 1f, d / 10f);
            matSuelo.SetTextureScale("_BaseMap", new Vector2(w / Baldosa, d / Baldosa));

            Muro(0, new Vector3(0f, Alto / 2f, d / 2f), w);
            Muro(1, new Vector3(0f, Alto / 2f, -d / 2f), w);
            Muro(2, new Vector3(w / 2f, Alto / 2f, 0f), d);
            Muro(3, new Vector3(-w / 2f, Alto / 2f, 0f), d);
            matMuroX.SetTextureScale("_BaseMap", new Vector2(w / 1.2f, 1f));
            matMuroZ.SetTextureScale("_BaseMap", new Vector2(d / 1.2f, 1f));

            techo.localPosition = new Vector3(0f, Alto, 0f);
            techo.localScale = new Vector3(w, d, 1f);
            foreach (Transform l in luces) Destroy(l.gameObject);
            for (var z = -d / 2f + PasoLuces / 2f; z < d / 2f; z += PasoLuces)
                SinSombra(GabineteNodo.Pieza(PrimitiveType.Quad, luces, new Vector3(0f, Alto - 0.03f, z),
                    new Vector3(w - 3f, 0.16f, 1f), matLuz, new Vector3(-90f, 0f, 0f)));

            rotulo.localPosition = new Vector3(0f, 3.1f, d / 2f - 0.05f);
        }

        void LateUpdate()
        {
            // El texto no se descarta por la cara trasera: se oculta cuando la cámara queda fuera del muro norte.
            var cam = Camera.main;
            if (cam != null) rotulo.gameObject.SetActive(cam.transform.position.z < tam.y / 2f);
        }

        void Muro(int i, Vector3 pos, float largo)
        {
            muros[i].localPosition = pos;
            muros[i].localScale = new Vector3(largo, Alto, 1f);
        }

        static Transform SinSombra(Transform t)
        {
            t.GetComponent<Renderer>().shadowCastingMode = ShadowCastingMode.Off;
            return t;
        }

        Material Texturizado(Texture2D baseMap, Texture2D emision, Color colorEmision, float metalico, float suavidad)
        {
            var m = planta.NuevoMat(Color.white, metalico, suavidad);
            m.SetTexture("_BaseMap", baseMap);
            if (emision != null)
            {
                m.SetTexture("_EmissionMap", emision);
                m.SetColor("_EmissionColor", colorEmision);
            }
            return m;
        }
    }
}
