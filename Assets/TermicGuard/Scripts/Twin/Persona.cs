using System;
using TermicGuard.UI;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using UnityEngine.Rendering;
using UnityEngine.Rendering.Universal;

namespace TermicGuard.Twin
{
    /// <summary>
    /// Técnico de centro de datos hecho de bloques, que recorre los pasillos de la sala.
    /// TAB: vista orbital ↔ caminar · WASD/flechas: moverse · SHIFT: correr · ESPACIO: saltar · V: 1ª/3ª persona ·
    /// ALT mantenido: libera el cursor para usar el panel · CLIC: inspecciona el rack bajo la mira.
    /// Proporciones en "píxeles" de bloque: 32 px = 1.8 m (piernas 12, torso 12, cabeza 8).
    /// En 1ª persona los brazos y la tablet se dibujan con una cámara overlay propia (capa
    /// <see cref="CapaBrazos"/>) para que nunca atraviesen un rack, con su propio FOV.
    /// </summary>
    public sealed class Persona : MonoBehaviour
    {
        const float P = 1.8f / 32f;
        const float VelPaso = 2.4f, VelCarrera = 4.8f, Sensibilidad = 0.1f;
        const float Gravedad = -22f, AlturaSalto = 1.1f, Coyote = 0.12f, BufferSalto = 0.12f;
        const float AlturaOjos = 1.62f, AlcanceClic = 6f, DuracionGolpe = 0.28f;
        const float FovOrbital = 40f, FovCaminar = 70f, FovCarrera = 77f;
        const int CapaIgnorar = 2;   // "Ignore Raycast": ni la persona ni los muros interceptan los clics
        const int CapaBrazos = 31;   // capa libre del proyecto, solo la ve la cámara de brazos

        public bool Caminando { get; private set; }

        ControladorPlanta planta;
        CamaraOrbital orbital;
        Camera cam, camBrazos;
        CharacterController cc;
        Transform cabeza, brazoI, brazoD, piernaI, piernaD;
        Transform vista, hombroI, hombroD;
        Renderer[] cuerpo;
        TextMeshProUGUI mira, objetivo, ayuda;
        TextMeshPro pantalla;
        float yaw, pitch, giroCuerpo, fase, amplitud, pesoAire, velY;
        float ultimoSuelo = -1f, pedidoSalto = -1f, hundimiento, golpe = 1f, proximaPantalla;
        Vector2 balanceo;
        bool terceraPersona, enAire;

        // ---------------- Construcción ----------------

        public static Persona Crear(ControladorPlanta planta, CamaraOrbital orbital, Transform canvas)
        {
            var go = new GameObject("Persona") { layer = CapaIgnorar };
            go.transform.position = new Vector3(0f, 0f, -planta.Sala.Tamano.y / 2f + 1.2f); // entrada de la sala, mirando a +Z
            var p = go.AddComponent<Persona>();
            p.planta = planta;
            p.orbital = orbital;
            p.cam = orbital.GetComponent<Camera>();
            p.cc = go.AddComponent<CharacterController>();
            p.cc.height = 1.8f;
            p.cc.radius = 0.3f;
            p.cc.center = Vector3.up * 0.9f;
            p.cc.stepOffset = 0.3f;
            p.cc.skinWidth = 0.03f;
            p.Construir();
            p.CrearUi(canvas);
            p.Alternar(false);
            return p;
        }

        sealed class Materiales
        {
            public Material Piel, Boca, Pelo, Polo, Pantalon, Zapato, Blanco, Iris, Negro, Cuero, Reflectante, Pantalla;
        }

        void Construir()
        {
            var m = new Materiales
            {
                Piel = planta.Mat(new Color(0.86f, 0.66f, 0.52f), 0f, 0.3f),
                Boca = planta.Mat(new Color(0.55f, 0.32f, 0.28f), 0f, 0.3f),
                Pelo = planta.Mat(new Color(0.13f, 0.09f, 0.07f), 0f, 0.2f),
                Polo = planta.Mat(new Color(0.08f, 0.13f, 0.24f), 0f, 0.35f),
                Pantalon = planta.Mat(new Color(0.17f, 0.18f, 0.2f), 0f, 0.4f),
                Zapato = planta.Mat(new Color(0.03f, 0.03f, 0.035f), 0.1f, 0.5f),
                Blanco = planta.Mat(new Color(0.95f, 0.95f, 0.95f), 0f, 0.5f),
                Iris = planta.Mat(new Color(0.12f, 0.25f, 0.4f), 0f, 0.8f),
                Negro = planta.Mat(new Color(0.04f, 0.04f, 0.045f), 0.3f, 0.5f),
                Cuero = planta.Mat(new Color(0.3f, 0.2f, 0.12f), 0f, 0.35f),
                Reflectante = planta.NuevoMat(Paleta.Acento, 0f, 0.6f),
                Pantalla = planta.NuevoMat(new Color(0.02f, 0.06f, 0.09f), 0f, 0.95f),
            };
            m.Reflectante.SetColor("_EmissionColor", Paleta.Acento * 0.7f);
            m.Pantalla.SetColor("_EmissionColor", new Color(0.04f, 0.2f, 0.32f));
            var t = transform;

            // Piernas: pivote en la cadera.
            piernaI = Articulacion(t, new Vector3(-2f, 12f, 0f));
            piernaD = Articulacion(t, new Vector3(2f, 12f, 0f));
            foreach (var pierna in new[] { piernaI, piernaD })
            {
                Bloque(pierna, new Vector3(0f, -5f, 0f), new Vector3(4f, 10f, 4f), m.Pantalon);
                Bloque(pierna, new Vector3(0f, -6f, 0f), new Vector3(4.1f, 0.6f, 4.1f), m.Reflectante); // banda en la rodilla
                Bloque(pierna, new Vector3(0f, -11f, 0.3f), new Vector3(4.1f, 2f, 4.6f), m.Zapato);
            }

            // Torso: polo de técnico, banda reflectante, credencial con cinta y cinturón de herramientas.
            Bloque(t, new Vector3(0f, 18f, 0f), new Vector3(8f, 12f, 4f), m.Polo);
            Bloque(t, new Vector3(0f, 19f, 0f), new Vector3(8.1f, 1f, 4.1f), m.Reflectante);
            Bloque(t, new Vector3(-2f, 22.6f, 2.05f), new Vector3(0.4f, 2.6f, 0.15f), m.Reflectante);
            Bloque(t, new Vector3(-2f, 20.6f, 2.1f), new Vector3(1.8f, 2.4f, 0.2f), m.Blanco);
            Bloque(t, new Vector3(0f, 12.7f, 0f), new Vector3(8.3f, 1.4f, 4.3f), m.Negro);
            Bloque(t, new Vector3(0f, 12.7f, 2.2f), new Vector3(1.4f, 1.2f, 0.2f), m.Blanco); // hebilla
            Bloque(t, new Vector3(4.6f, 11.8f, 0.6f), new Vector3(1.4f, 3f, 2.6f), m.Cuero);  // bolsa de herramientas
            Bloque(t, new Vector3(-4.5f, 12f, -0.4f), new Vector3(1.2f, 2.2f, 1.8f), m.Cuero);

            // Brazos: pivote en el hombro; manga + banda + mano. El izquierdo sostiene la tablet.
            brazoI = Articulacion(t, new Vector3(-6f, 24f, 0f));
            brazoD = Articulacion(t, new Vector3(6f, 24f, 0f));
            Brazo(brazoI, m);
            Brazo(brazoD, m);
            // Tablet agarrada por el borde, más allá de la mano; pantalla por ambas caras para que se vea desde cualquier ángulo.
            Bloque(brazoI, new Vector3(0f, -13.2f, 0.6f), new Vector3(5f, 4.2f, 0.5f), m.Negro);
            foreach (var z in new[] { 0.3f, 0.9f })
                Bloque(brazoI, new Vector3(0f, -13.2f, z), new Vector3(4.4f, 3.6f, 0.1f), m.Pantalla);

            // Cabeza: pivote en el cuello; el frente mira a +Z. Headset con micro.
            cabeza = Articulacion(t, new Vector3(0f, 24f, 0f));
            Bloque(cabeza, new Vector3(0f, 4f, 0f), new Vector3(8f, 8f, 8f), m.Piel);
            Bloque(cabeza, new Vector3(0f, 7.6f, -0.2f), new Vector3(8.3f, 1.2f, 8.5f), m.Pelo);
            Bloque(cabeza, new Vector3(0f, 5f, -3.7f), new Vector3(8.3f, 5.5f, 1f), m.Pelo);
            foreach (var x in new[] { -2f, 2f })
            {
                Bloque(cabeza, new Vector3(x, 4.5f, 4.02f), new Vector3(2f, 1f, 0.1f), m.Blanco);
                Bloque(cabeza, new Vector3(x + (x < 0 ? 0.5f : -0.5f), 4.5f, 4.06f), new Vector3(1f, 1f, 0.1f), m.Iris);
            }
            Bloque(cabeza, new Vector3(0f, 2f, 4.02f), new Vector3(2.5f, 0.6f, 0.1f), m.Boca);
            Bloque(cabeza, new Vector3(0f, 8.5f, 0f), new Vector3(9f, 0.7f, 1.4f), m.Negro);
            foreach (var x in new[] { -4.4f, 4.4f })
                Bloque(cabeza, new Vector3(x, 4.5f, 0f), new Vector3(1f, 3f, 3f), m.Negro);
            Bloque(cabeza, new Vector3(4.4f, 3f, 2.2f), new Vector3(0.4f, 0.4f, 3.6f), m.Negro);
            Bloque(cabeza, new Vector3(3.6f, 2.8f, 4.1f), new Vector3(0.9f, 0.9f, 0.9f), m.Reflectante);

            cuerpo = GetComponentsInChildren<Renderer>();
            ConstruirVista(m);
        }

        static void Brazo(Transform hombro, Materiales m)
        {
            Bloque(hombro, new Vector3(0f, -2.5f, 0f), new Vector3(4f, 5f, 4f), m.Polo);
            Bloque(hombro, new Vector3(0f, -4.5f, 0f), new Vector3(4.1f, 0.8f, 4.1f), m.Reflectante);
            Bloque(hombro, new Vector3(0f, -8.5f, 0f), new Vector3(3.8f, 7f, 3.8f), m.Piel);
        }

        /// <summary>Brazos y tablet de 1ª persona, hijos de la cámara principal, dibujados por la cámara overlay.</summary>
        void ConstruirVista(Materiales m)
        {
            camBrazos = new GameObject("CamaraBrazos", typeof(Camera)).GetComponent<Camera>();
            camBrazos.transform.SetParent(cam.transform, false);
            camBrazos.cullingMask = 1 << CapaBrazos;
            camBrazos.fieldOfView = 55f;
            camBrazos.nearClipPlane = 0.01f;
            camBrazos.farClipPlane = 5f;
            var datos = camBrazos.GetUniversalAdditionalCameraData();
            datos.renderType = CameraRenderType.Overlay;
            datos.renderShadows = false;
            datos.renderPostProcessing = true;
            cam.GetUniversalAdditionalCameraData().cameraStack.Add(camBrazos);
            cam.cullingMask &= ~(1 << CapaBrazos);

            vista = new GameObject("VistaBrazos").transform;
            vista.SetParent(cam.transform, false);
            hombroD = Articulacion(vista, Vector3.zero);
            hombroD.localPosition = new Vector3(0.27f, -0.21f, 0f);
            hombroD.localScale = Vector3.one * 0.55f;
            Brazo(hombroD, m);
            hombroI = Articulacion(vista, Vector3.zero);
            hombroI.localPosition = new Vector3(-0.3f, -0.25f, 0f);
            hombroI.localRotation = Quaternion.Euler(-92f, 18f, 0f);
            hombroI.localScale = Vector3.one * 0.55f;
            Brazo(hombroI, m);

            // Tablet de diagnóstico: muestra en vivo el rack apuntado.
            var tablet = GabineteNodo.Pieza(PrimitiveType.Cube, vista, new Vector3(-0.15f, -0.14f, 0.38f), new Vector3(0.17f, 0.115f, 0.01f), m.Negro, new Vector3(-12f, 10f, 0f));
            GabineteNodo.Pieza(PrimitiveType.Cube, tablet, new Vector3(0f, 0f, -0.55f), new Vector3(0.92f, 0.88f, 0.1f), m.Pantalla);
            pantalla = new GameObject("Pantalla").AddComponent<TextMeshPro>();
            pantalla.transform.SetParent(tablet, false);
            pantalla.transform.localPosition = new Vector3(0f, 0f, -0.7f);
            pantalla.transform.localScale = new Vector3(1f / 0.17f, 1f / 0.115f, 1f) * 0.01f; // deshace la escala de la tablet
            pantalla.rectTransform.sizeDelta = new Vector2(15f, 9.6f);
            pantalla.enableAutoSizing = true;
            pantalla.fontSizeMin = 4f;
            pantalla.fontSizeMax = 12f;
            pantalla.alignment = TextAlignmentOptions.TopLeft;
            pantalla.margin = new Vector4(0.6f, 0.5f, 0.6f, 0.5f);
            pantalla.color = Paleta.Texto;

            foreach (var r in vista.GetComponentsInChildren<Renderer>(true))
            {
                r.gameObject.layer = CapaBrazos;
                r.shadowCastingMode = ShadowCastingMode.Off;
            }
        }

        static Transform Articulacion(Transform padre, Vector3 pixeles)
        {
            var a = new GameObject("Articulacion").transform;
            a.SetParent(padre, false);
            a.localPosition = pixeles * P;
            return a;
        }

        static void Bloque(Transform padre, Vector3 pixeles, Vector3 tamano, Material m) =>
            GabineteNodo.Pieza(PrimitiveType.Cube, padre, pixeles * P, tamano * P, m);

        void CrearUi(Transform canvas)
        {
            mira = Ui.Texto(canvas, 30);
            mira.alignment = TextAlignmentOptions.Center;
            mira.text = "+";
            Ui.Anclar(mira.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(-20, -20), new Vector2(20, 20));

            objetivo = Ui.Texto(canvas, 17);
            objetivo.alignment = TextAlignmentOptions.Top;
            Ui.Anclar(objetivo.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(-300, -70), new Vector2(300, -26));

            ayuda = Ui.Texto(canvas, 16);
            ayuda.alignment = TextAlignmentOptions.BottomLeft;
            Ui.Anclar(ayuda.rectTransform, Vector2.zero, Vector2.zero, new Vector2(20, 16), new Vector2(1400, 60));
        }

        // ---------------- Modo ----------------

        void Alternar(bool caminar)
        {
            Caminando = caminar;
            orbital.enabled = !caminar; // la cámara orbital retoma su encuadre anterior al volver
            cam.nearClipPlane = caminar ? 0.05f : 0.3f;
            cam.fieldOfView = caminar ? FovCaminar : FovOrbital;
            Cursor.lockState = caminar ? CursorLockMode.Locked : CursorLockMode.None;
            Cursor.visible = !caminar;
            if (caminar)
            {
                yaw = giroCuerpo;
                pitch = 5f;
            }
            Vista();
            mira.gameObject.SetActive(caminar);
            objetivo.gameObject.SetActive(caminar);

            string Tecla(string k) => Paleta.Pintar($"<b>{k}</b>", Paleta.Acento);
            ayuda.text = caminar
                ? $"{Tecla("WASD")} moverse   {Tecla("SHIFT")} correr   {Tecla("ESPACIO")} saltar   {Tecla("V")} 1ª/3ª persona   " +
                  $"{Tecla("ALT")} cursor   {Tecla("CLIC")} inspeccionar rack   {Tecla("TAB")} vista general"
                : $"{Tecla("TAB")} recorrer la sala a pie";
        }

        /// <summary>1ª persona: cuerpo solo como sombra + brazos overlay. 3ª persona u orbital: cuerpo completo.</summary>
        void Vista()
        {
            var primera = Caminando && !terceraPersona;
            foreach (var r in cuerpo) r.shadowCastingMode = primera ? ShadowCastingMode.ShadowsOnly : ShadowCastingMode.On;
            vista.gameObject.SetActive(primera);
            camBrazos.enabled = primera;
        }

        // ---------------- Bucle ----------------

        void Update()
        {
            var kb = Keyboard.current;
            var raton = Mouse.current;
            if (kb == null) return;
            var dt = Time.deltaTime;
            var ahora = Time.time;

            if (kb.tabKey.wasPressedThisFrame) Alternar(!Caminando);
            else if (Caminando && kb.escapeKey.wasPressedThisFrame) Alternar(false);
            if (Caminando && kb.vKey.wasPressedThisFrame)
            {
                terceraPersona = !terceraPersona;
                Vista();
            }

            var entrada = Vector2.zero;
            var correr = false;
            var giroRaton = Vector2.zero;
            if (Caminando)
            {
                var cursorLibre = kb.leftAltKey.isPressed;
                Cursor.lockState = cursorLibre ? CursorLockMode.None : CursorLockMode.Locked;
                Cursor.visible = cursorLibre;
                if (!cursorLibre && raton != null)
                {
                    giroRaton = raton.delta.ReadValue() * Sensibilidad;
                    yaw += giroRaton.x;
                    pitch = Mathf.Clamp(pitch - giroRaton.y, -80f, 80f);
                    if (raton.leftButton.wasPressedThisFrame) Inspeccionar();
                }
                entrada = new Vector2(
                    Tecla(kb.dKey, kb.rightArrowKey) - Tecla(kb.aKey, kb.leftArrowKey),
                    Tecla(kb.wKey, kb.upArrowKey) - Tecla(kb.sKey, kb.downArrowKey));
                entrada = Vector2.ClampMagnitude(entrada, 1f);
                correr = kb.leftShiftKey.isPressed && entrada.y > 0f; // solo se corre hacia delante
                if (kb.spaceKey.wasPressedThisFrame) pedidoSalto = ahora;
            }

            // Suelo, aterrizaje y salto (con coyote time y buffer: el salto entra aunque se pulse un pelín antes/después).
            var enSuelo = cc.isGrounded;
            if (enSuelo)
            {
                ultimoSuelo = ahora;
                if (enAire && velY < -4f) hundimiento = Mathf.Min(0.12f, -velY * 0.012f); // golpe de cámara al aterrizar
                enAire = false;
                if (velY < 0f) velY = -2f;
            }
            if (ahora - pedidoSalto <= BufferSalto && ahora - ultimoSuelo <= Coyote && velY <= 0f)
            {
                velY = Mathf.Sqrt(2f * -Gravedad * AlturaSalto);
                pedidoSalto = ultimoSuelo = -1f;
                enAire = true;
            }
            if (!enSuelo) enAire = true;
            velY += Gravedad * dt;

            // Movimiento relativo a la mirada; racks y muros (colliders) frenan al CharacterController.
            var vel = Quaternion.Euler(0f, yaw, 0f) * new Vector3(entrada.x, 0f, entrada.y) * (correr ? VelCarrera : VelPaso);
            var choque = cc.Move((vel + Vector3.up * velY) * dt);
            if ((choque & CollisionFlags.Above) != 0 && velY > 0f) velY = 0f; // cabeza contra el techo/bandeja

            // Cuerpo: en 1ª persona sigue a la mirada; en 3ª gira hacia donde camina.
            if (Caminando && !terceraPersona) giroCuerpo = yaw;
            else if (vel.sqrMagnitude > 0.01f)
                giroCuerpo = Mathf.MoveTowardsAngle(giroCuerpo, Quaternion.LookRotation(vel).eulerAngles.y, 540f * dt);
            transform.rotation = Quaternion.Euler(0f, giroCuerpo, 0f);

            var rapidez = enSuelo ? vel.magnitude : 0f;
            fase += rapidez * dt * 3.5f;
            amplitud = Mathf.MoveTowards(amplitud, rapidez > 0.1f ? 20f + 30f * rapidez / VelCarrera : 0f, 180f * dt);
            pesoAire = Mathf.MoveTowards(pesoAire, enSuelo ? 0f : 1f, dt * 7f);
            hundimiento = Mathf.Lerp(hundimiento, 0f, 1f - Mathf.Exp(-9f * dt));
            golpe = Mathf.Min(1f, golpe + dt / DuracionGolpe);
            balanceo = Vector2.Lerp(balanceo, Vector2.ClampMagnitude(-giroRaton * 0.004f, 0.035f), 1f - Mathf.Exp(-10f * dt));
            if (Caminando) cam.fieldOfView = Mathf.Lerp(cam.fieldOfView, correr && rapidez > 0.1f ? FovCarrera : FovCaminar, 1f - Mathf.Exp(-6f * dt));

            AnimarCuerpo();
        }

        static float Tecla(KeyControl a, KeyControl b) => a.isPressed || b.isPressed ? 1f : 0f;

        void AnimarCuerpo()
        {
            // Balanceo en oposición; en el aire, pose de salto (piernas abiertas, brazos hacia fuera).
            var s = Mathf.Sin(fase) * amplitud;
            piernaI.localRotation = Quaternion.Euler(Mathf.Lerp(s, -28f, pesoAire), 0f, 0f);
            piernaD.localRotation = Quaternion.Euler(Mathf.Lerp(-s, 18f, pesoAire), 0f, 0f);
            brazoI.localRotation = Quaternion.Euler(Mathf.Lerp(-40f - s * 0.3f, -60f, pesoAire), 0f, Mathf.Lerp(0f, -25f, pesoAire)); // sostiene la tablet
            var golpeD = Mathf.Sin(golpe * Mathf.PI) * -70f;
            brazoD.localRotation = Quaternion.Euler(Mathf.Lerp(s * 0.8f, -20f, pesoAire) + golpeD, 0f, Mathf.Lerp(0f, 30f, pesoAire));
            var giroCabeza = Caminando ? Mathf.Clamp(Mathf.DeltaAngle(giroCuerpo, yaw), -60f, 60f) : 0f;
            cabeza.localRotation = Quaternion.Euler(Caminando ? Mathf.Clamp(pitch, -40f, 40f) : 0f, giroCabeza, 0f);
        }

        void LateUpdate()
        {
            if (!Caminando) return;
            var mirada = Quaternion.Euler(pitch, yaw, 0f);
            var paso = amplitud / 50f; // 0..1 según lo rápido que camina
            var ojos = transform.position + Vector3.up * (AlturaOjos - hundimiento);
            if (!terceraPersona)
            {
                // Balanceo de cabeza al andar (dos pasos por ciclo).
                ojos += Vector3.up * (Mathf.Abs(Mathf.Sin(fase)) * 0.035f * paso);
                cam.transform.SetPositionAndRotation(ojos + Quaternion.Euler(0f, yaw, 0f) * Vector3.forward * 0.12f, mirada);
                AnimarVista(paso);
            }
            else
            {
                // Cámara al hombro; se acerca si un rack o un muro se interpone.
                var atras = mirada * new Vector3(0.45f, 0.1f, -2.6f);
                var dist = atras.magnitude;
                if (Physics.SphereCast(ojos, 0.2f, atras / dist, out var hit, dist, ~0, QueryTriggerInteraction.Ignore))
                    dist = Mathf.Max(0.3f, hit.distance);
                cam.transform.SetPositionAndRotation(ojos + atras.normalized * dist, mirada);
            }

            var g = Apuntado();
            mira.color = g != null ? Paleta.Acento : new Color(1f, 1f, 1f, 0.7f);
            objetivo.text = g != null ? $"{Paleta.Pintar("CLIC", Paleta.Acento)}  inspeccionar <b><noparse>{g.Id}</noparse></b>" : "";
            if (Time.unscaledTime >= proximaPantalla)
            {
                proximaPantalla = Time.unscaledTime + 0.2f;
                pantalla.text = TextoPantalla(g);
            }
        }

        void AnimarVista(float paso)
        {
            // Bob en ocho al andar, inercia al girar el ratón, hundimiento al aterrizar y arrastre en el aire.
            vista.localPosition = new Vector3(
                Mathf.Sin(fase) * 0.012f * paso + balanceo.x,
                -Mathf.Abs(Mathf.Cos(fase)) * 0.014f * paso + balanceo.y - hundimiento * 0.4f + pesoAire * 0.025f,
                0f);
            // Golpe de inspección (al hacer clic): el brazo derecho se lanza hacia delante y vuelve.
            var g = Mathf.Sin(golpe * Mathf.PI);
            hombroD.localRotation = Quaternion.Euler(-95f - 30f * g, -12f + 25f * g, 0f);
            hombroD.localPosition = new Vector3(0.27f - 0.05f * g, -0.21f + 0.04f * g, 0.08f * g);
        }

        string TextoPantalla(GabineteNodo g)
        {
            var cab = Paleta.Pintar("<size=70%><b>TERMICGUARD</b> · SCAN</size>", Paleta.Acento);
            var e = g != null ? planta.Registro.Obtener(g.Id) : null;
            if (e == null) return $"{cab}\n{Paleta.Pintar("Apunta a un rack…", Paleta.TextoTenue)}";
            var visual = planta.Registro.Visual(e, DateTime.UtcNow);
            string T(float? v) => v.HasValue ? Paleta.Pintar(Paleta.Temp(v), Paleta.ColorTemperatura(v.Value)) : "—";
            return $"{cab}\n<b><noparse>{e.Id}</noparse></b>\nT1 {T(e.T1)}\nT2 {T(e.T2)}\n" +
                   $"<size=80%>{Paleta.Pintar("●", Paleta.ColorVisual(visual))} {Paleta.TextoVisual(visual)} · " +
                   $"{Paleta.Pintar(e.Sync.ToString(), Paleta.ColorSync(e.Sync))}</size>";
        }

        GabineteNodo Apuntado()
        {
            var alcance = AlcanceClic + (terceraPersona ? 2.6f : 0f);
            return Physics.Raycast(cam.transform.position, cam.transform.forward, out var hit, alcance)
                ? hit.collider.GetComponentInParent<GabineteNodo>()
                : null;
        }

        void Inspeccionar()
        {
            golpe = 0f;
            var g = Apuntado();
            if (g != null) planta.Seleccionar(g.Id);
        }

        void OnDisable()
        {
            Cursor.lockState = CursorLockMode.None;
            Cursor.visible = true;
        }
    }
}
