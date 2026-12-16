using System;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;

namespace TermicGuard.Twin
{
    /// <summary>
    /// Cámara orbital: arrastrar = rotar (con inercia), rueda = zoom, clic / doble clic = selección.
    /// Todo el suavizado es exponencial en función de dt, así que no depende de los fps.
    /// </summary>
    public sealed class CamaraOrbital : MonoBehaviour
    {
        const float Sensibilidad = 0.25f;   // grados por píxel
        const float Amortiguacion = 4f;     // 1/s, frenado de la inercia
        const float Seguimiento = 12f;      // 1/s, suavizado hacia el objetivo
        const float UmbralArrastre = 6f;    // px para distinguir clic de arrastre
        const float DobleClicS = 0.35f;

        /// <summary>(collider bajo el puntero o null, es doble clic)</summary>
        public event Action<Collider, bool> Clic;

        Camera cam;
        float yaw = 30f, pitch = 35f, distancia = 14f;
        float yawObj = 30f, pitchObj = 35f, distObj = 14f;
        Vector3 centro, centroObj;
        Vector2 velocidad;   // grados/s de inercia
        bool presionado, arrastrando, enfocado;
        Vector2 inicioPresion;
        float ultimoClic = -10f, tamanoRejilla = 3.4f;
        Collider ultimoCol;

        void Awake() => cam = GetComponent<Camera>();

        /// <summary>Ajusta la distancia para que quepa la rejilla (salvo que el usuario haya enfocado un gabinete).</summary>
        public void Encuadrar(float tamano)
        {
            tamanoRejilla = tamano;
            if (enfocado) return;
            centroObj = Vector3.up * 1f;
            distObj = Mathf.Clamp(tamano * 1.9f + 6f, 8f, 80f);
        }

        public void Enfocar(Vector3 punto, float dist)
        {
            enfocado = true;
            centroObj = punto;
            distObj = dist;
        }

        void Update()
        {
            var dt = Time.unscaledDeltaTime;
            var raton = Mouse.current;
            if (raton != null) Entrada(raton, dt);

            // Inercia: sigue girando tras soltar y frena exponencialmente.
            if (!arrastrando)
            {
                yawObj += velocidad.x * dt;
                pitchObj -= velocidad.y * dt;
                velocidad *= Mathf.Exp(-Amortiguacion * dt);
            }
            pitchObj = Mathf.Clamp(pitchObj, 8f, 85f);

            var k = 1f - Mathf.Exp(-Seguimiento * dt);
            yaw = Mathf.Lerp(yaw, yawObj, k);
            pitch = Mathf.Lerp(pitch, pitchObj, k);
            distancia = Mathf.Lerp(distancia, distObj, k);
            centro = Vector3.Lerp(centro, centroObj, k);

            var rot = Quaternion.Euler(pitch, yaw, 0f);
            transform.SetPositionAndRotation(centro + rot * new Vector3(0f, 0f, -distancia), rot);
        }

        void Entrada(Mouse raton, float dt)
        {
            var pos = raton.position.ReadValue();
            var sobreUi = EventSystem.current != null && EventSystem.current.IsPointerOverGameObject();

            if (raton.leftButton.wasPressedThisFrame && !sobreUi)
            {
                presionado = true;
                arrastrando = false;
                inicioPresion = pos;
                velocidad = Vector2.zero;
            }

            if (presionado && raton.leftButton.isPressed)
            {
                if (!arrastrando && (pos - inicioPresion).magnitude > UmbralArrastre) arrastrando = true;
                if (arrastrando)
                {
                    var d = raton.delta.ReadValue() * Sensibilidad;
                    yawObj += d.x;
                    pitchObj -= d.y;
                    if (dt > 0f) velocidad = Vector2.Lerp(velocidad, d / dt, 0.5f);
                }
            }

            if (presionado && raton.leftButton.wasReleasedThisFrame)
            {
                presionado = false;
                if (!arrastrando) AlClic(pos);
                arrastrando = false;
            }

            var rueda = raton.scroll.ReadValue().y;
            if (Mathf.Abs(rueda) > 0.01f && !sobreUi)
                distObj = Mathf.Clamp(distObj * Mathf.Pow(0.88f, Mathf.Sign(rueda)), 3f, 80f);
        }

        void AlClic(Vector2 pos)
        {
            Physics.Raycast(cam.ScreenPointToRay(pos), out var hit, 500f);
            var col = hit.collider;
            var doble = Time.unscaledTime - ultimoClic < DobleClicS && col != null && col == ultimoCol;
            ultimoClic = Time.unscaledTime;
            ultimoCol = col;
            if (col == null || col.name == "Suelo")
            {
                if (!doble) return;
                enfocado = false; // doble clic en el vacío: vuelve a la vista general
                Encuadrar(tamanoRejilla);
                return;
            }
            Clic?.Invoke(col, doble);
        }
    }
}
