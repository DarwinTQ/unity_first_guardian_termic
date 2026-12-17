using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using TermicGuard.Config;
using TermicGuard.Datos;
using TermicGuard.Servicios;
using TermicGuard.UI;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TermicGuard.Twin
{
    /// <summary>
    /// Raíz de la escena PlantaTermica. Dueño del estado central (RegistroNodos) y de los dos caminos de datos:
    /// MQTT = vivo, REST = autoritativo. Cada camino falla por separado; la escena nunca cae en bloque.
    /// </summary>
    public sealed class ControladorPlanta : MonoBehaviour
    {
        const float SeparacionX = GabineteNodo.AnchoModulo; // módulos contiguos = fila continua de racks
        const float SeparacionZ = 4.2f;                      // fila + pasillo frío + pasillo caliente
        const int MuestrasLatencia = 20;

        [SerializeField] AjustesTermicGuard ajustes;
        [Tooltip("Material URP/Lit con _EMISSION activo; se referencia aquí para que el shader entre en el build.")]
        [SerializeField] Material materialBase;

        public AjustesTermicGuard Ajustes => ajustes;
        public RegistroNodos Registro { get; private set; }
        public SalaDatos Sala { get; private set; }
        public ServicioMqtt Mqtt { get; private set; }

        /// <summary>null = aún sin sondear.</summary>
        public bool? ApiDisponible { get; private set; }
        public IReadOnlyCollection<double?> Latencias => latencias;
        readonly Queue<double?> latencias = new Queue<double?>();

        /// <summary>T_conv medido por el backend; null hasta la primera respuesta.</summary>
        public MetricasTwin Convergencia { get; private set; }

        public string Seleccionado { get; private set; }
        public IReadOnlyList<Comando> Historial { get; private set; } = Array.Empty<Comando>();
        public bool Enviando { get; private set; }
        public string MensajeComando { get; private set; } = "";

        ApiRest api;
        CamaraOrbital camara;
        PanelNodo panel;
        readonly Dictionary<string, GabineteNodo> gabinetes = new Dictionary<string, GabineteNodo>();
        readonly Dictionary<(Color, float, float), Material> materiales = new Dictionary<(Color, float, float), Material>();

        void Awake()
        {
            ajustes = ajustes != null ? Instantiate(ajustes) : ScriptableObject.CreateInstance<AjustesTermicGuard>();
            var ruta = ajustes.AplicarArchivoExterno();
            Debug.Log($"[TermicGuard] Host {ajustes.host} (config: {ruta ?? "asset"})");

            Registro = new RegistroNodos(ajustes.prefijoTopicos, ajustes.maxLecturasPorNodo, ajustes.ventanaActivoS);
            Registro.NodoAgregado += e => CrearGabinete(e.Id);
            api = new ApiRest(ajustes.UrlApi, TimeSpan.FromSeconds(4));
            Mqtt = new ServicioMqtt(ajustes);
            Mqtt.Iniciar();

            ConstruirEscenario();
        }

        void Start()
        {
            BucleRest();
            BucleLatencia();
        }

        void OnDestroy()
        {
            Mqtt?.Dispose();
            api?.Dispose();
        }

        void Update()
        {
            // Vaciar la cola MQTT en el hilo principal (con tope por frame).
            var ahora = DateTime.UtcNow;
            for (var i = 0; i < 1000 && Mqtt.Sacar(out var m); i++)
                if (!Registro.AplicarMensajeMqtt(m.Topico, m.Contenido, ahora))
                    Debug.LogWarning($"[TermicGuard] Mensaje MQTT ignorado: {m.Topico}");
        }

        // ---------------- Bucles REST (cada N s, nunca por frame) ----------------

        async void BucleRest()
        {
            var ct = destroyCancellationToken;
            while (!ct.IsCancellationRequested)
            {
                await RefrescarRest();
                try { await Task.Delay(TimeSpan.FromSeconds(Mathf.Max(1f, ajustes.intervaloRestS)), ct); }
                catch (OperationCanceledException) { return; }
            }
        }

        async Task RefrescarRest()
        {
            var ct = destroyCancellationToken;
            try
            {
                var twins = await api.Twins();
                if (ct.IsCancellationRequested) return;
                foreach (var t in twins) Registro.AplicarTwin(t);
            }
            catch (Exception ex) { Debug.LogWarning($"[TermicGuard] /twins: {ex.Message}"); }

            try
            {
                var dispositivos = await api.Dispositivos();
                if (ct.IsCancellationRequested) return;
                foreach (var d in dispositivos) Registro.AplicarDispositivo(d);
            }
            catch (Exception ex) { Debug.LogWarning($"[TermicGuard] /dispositivos: {ex.Message}"); }

            try { Convergencia = await api.MetricasTwin(); }
            catch (Exception ex) { Debug.LogWarning($"[TermicGuard] /metricas/twin: {ex.Message}"); }

            await CargarHistorial(Seleccionado);
        }

        async void BucleLatencia()
        {
            var ct = destroyCancellationToken;
            while (!ct.IsCancellationRequested)
            {
                var ms = await api.MedirLatencia();
                if (ct.IsCancellationRequested) return;
                ApiDisponible = ms.HasValue;
                latencias.Enqueue(ms); // una sonda fallida también es una muestra
                while (latencias.Count > MuestrasLatencia) latencias.Dequeue();
                try { await Task.Delay(TimeSpan.FromSeconds(Mathf.Max(1f, ajustes.intervaloRestS)), ct); }
                catch (OperationCanceledException) { return; }
            }
        }

        async Task CargarHistorial(string id)
        {
            if (id == null) return;
            try
            {
                var h = await api.Historial(id, 5);
                if (id == Seleccionado) Historial = h.Take(5).ToList();
            }
            catch (Exception ex) { Debug.LogWarning($"[TermicGuard] historial: {ex.Message}"); }
        }

        // ---------------- Selección y comando ----------------

        public async void Seleccionar(string id)
        {
            if (id == Seleccionado) return;
            Seleccionado = id;
            Historial = Array.Empty<Comando>();
            MensajeComando = "";
            foreach (var g in gabinetes.Values) g.Seleccionado = g.Id == id;
            panel.Mostrar(id);

            // Precarga REST de la gráfica; después la alimenta solo MQTT.
            var ct = destroyCancellationToken;
            try
            {
                var lecturas = await api.Lecturas(id, ajustes.maxLecturasPorNodo);
                if (!ct.IsCancellationRequested) Registro.FusionarLecturas(id, lecturas);
            }
            catch (Exception ex) { Debug.LogWarning($"[TermicGuard] /lecturas: {ex.Message}"); }
            await CargarHistorial(id);
        }

        public void Deseleccionar()
        {
            Seleccionado = null;
            foreach (var g in gabinetes.Values) g.Seleccionado = false;
        }

        /// <summary>Única escritura del cliente: PUT /twins/{nodo}/desired. Nunca se publica en MQTT.</summary>
        public async void EnviarDeseado(string id, bool relay)
        {
            if (Enviando) return;
            Enviando = true;
            MensajeComando = "Enviando…";
            try
            {
                await api.PonerDeseado(id, relay);
                Registro.AplicarTwin(await api.Twin(id)); // trae desired nuevo → PENDING hasta el ack
                MensajeComando = $"Orden enviada: ventilador {(relay ? "encendido" : "apagado")}.";
            }
            catch (Exception ex)
            {
                MensajeComando = Paleta.Pintar($"Error al enviar: {ex.Message}", Paleta.Alarma);
            }
            finally
            {
                Enviando = false;
            }
        }

        // ---------------- Escena ----------------

        public Material Mat(Color color, float metalico = 0.1f, float suavidad = 0.4f)
        {
            if (materiales.TryGetValue((color, metalico, suavidad), out var m)) return m;
            m = NuevoMat(color, metalico, suavidad);
            materiales[(color, metalico, suavidad)] = m;
            return m;
        }

        /// <summary>Material propio (no compartido) para piezas que cambian de color.</summary>
        public Material NuevoMat(Color color, float metalico = 0.1f, float suavidad = 0.4f)
        {
            var m = materialBase != null ? new Material(materialBase) : new Material(Shader.Find("Universal Render Pipeline/Lit"));
            m.SetColor("_BaseColor", color);
            m.SetFloat("_Metallic", metalico);
            m.SetFloat("_Smoothness", suavidad);
            m.SetColor("_EmissionColor", Color.black);
            m.EnableKeyword("_EMISSION");
            return m;
        }

        void ConstruirEscenario()
        {
            RenderSettings.ambientMode = AmbientMode.Trilight;
            RenderSettings.ambientSkyColor = new Color(0.30f, 0.36f, 0.46f);
            RenderSettings.ambientEquatorColor = new Color(0.12f, 0.15f, 0.20f);
            RenderSettings.ambientGroundColor = new Color(0.04f, 0.05f, 0.07f);
            // La escena guarda fog activo para que el build no descarte sus variantes de shader.
            RenderSettings.fog = true;
            RenderSettings.fogMode = FogMode.ExponentialSquared;
            RenderSettings.fogColor = Paleta.FondoEscena;
            RenderSettings.fogDensity = 0.012f;

            // Luz cenital fría (las luminarias del techo son solo emisivas).
            var luz = new GameObject("Luz", typeof(Light)).GetComponent<Light>();
            luz.type = LightType.Directional;
            luz.color = new Color(0.82f, 0.9f, 1f);
            luz.intensity = 1.0f;
            luz.shadows = LightShadows.Soft;
            luz.shadowStrength = 0.75f;
            luz.transform.rotation = Quaternion.Euler(68f, -28f, 0f);

            Sala = SalaDatos.Crear(this);

            var cam = Camera.main;
            if (cam == null)
            {
                cam = new GameObject("Camara", typeof(Camera)).GetComponent<Camera>();
                cam.tag = "MainCamera";
            }
            cam.clearFlags = CameraClearFlags.SolidColor;
            cam.backgroundColor = Paleta.FondoEscena;
            cam.fieldOfView = 40f;
            cam.allowHDR = true;
            var datosCam = cam.GetUniversalAdditionalCameraData();
            datosCam.renderPostProcessing = true;
            datosCam.antialiasing = AntialiasingMode.SubpixelMorphologicalAntiAliasing;
            datosCam.antialiasingQuality = AntialiasingQuality.High;
            PostProceso();
            camara = cam.gameObject.AddComponent<CamaraOrbital>();
            camara.Clic += AlClic;

            var canvas = Ui.CrearCanvas();
            BarraSuperior.Crear(canvas.transform, this);
            PanelEdge.Crear(canvas.transform, this);
            panel = PanelNodo.Crear(canvas.transform, this);
            Persona.Crear(this, camara, canvas.transform);
        }

        /// <summary>Volumen global: bloom para LEDs y luminarias, ACES, viñeta suave.</summary>
        static void PostProceso()
        {
            var vol = new GameObject("PostProceso").AddComponent<Volume>();
            vol.isGlobal = true;
            vol.priority = 10f;
            var perfil = vol.profile; // instancia propia, no toca assets del proyecto

            var bloom = perfil.Add<Bloom>();
            bloom.threshold.Override(0.95f);
            bloom.intensity.Override(0.9f);
            bloom.scatter.Override(0.65f);
            bloom.highQualityFiltering.Override(true);

            perfil.Add<Tonemapping>().mode.Override(TonemappingMode.ACES);

            var color = perfil.Add<ColorAdjustments>();
            color.postExposure.Override(0.45f);
            color.contrast.Override(12f);
            color.saturation.Override(8f);

            var vineta = perfil.Add<Vignette>();
            vineta.intensity.Override(0.3f);
            vineta.smoothness.Override(0.45f);
        }

        void AlClic(Collider col, bool doble)
        {
            var g = col != null ? col.GetComponentInParent<GabineteNodo>() : null;
            if (g == null) return;
            Seleccionar(g.Id);
            if (doble) camara.Enfocar(g.transform.position + new Vector3(0f, 1.2f, -0.6f), 6.5f);
        }

        void CrearGabinete(string id)
        {
            gabinetes[id] = GabineteNodo.Crear(id, this);
            // Rejilla cuadrada centrada en el origen; orden estable por id.
            var ids = gabinetes.Keys.OrderBy(k => k, StringComparer.Ordinal).ToList();
            var columnas = Mathf.CeilToInt(Mathf.Sqrt(ids.Count));
            var filas = Mathf.CeilToInt(ids.Count / (float)columnas);
            for (var i = 0; i < ids.Count; i++)
            {
                float x = (i % columnas - (columnas - 1) / 2f) * SeparacionX;
                float z = ((filas - 1) / 2f - i / columnas) * SeparacionZ;
                gabinetes[ids[i]].PosicionObjetivo = new Vector3(x, 0f, z);
            }
            Sala.Ajustar(columnas * SeparacionX, filas * SeparacionZ);
            camara.Encuadrar(Mathf.Max(columnas * SeparacionX, filas * SeparacionZ));
        }
    }
}
