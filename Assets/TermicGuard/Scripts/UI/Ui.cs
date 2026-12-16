using System;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem.UI;
using UnityEngine.UI;

namespace TermicGuard.UI
{
    /// <summary>Fábrica mínima de uGUI por código (sin prefabs).</summary>
    public static class Ui
    {
        public static Canvas CrearCanvas()
        {
            var go = new GameObject("Canvas", typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            var canvas = go.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var escala = go.GetComponent<CanvasScaler>();
            escala.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            escala.referenceResolution = new Vector2(1920, 1080);
            escala.matchWidthOrHeight = 0.5f;

            if (EventSystem.current == null)
            {
                var es = new GameObject("EventSystem", typeof(EventSystem), typeof(InputSystemUIInputModule));
                es.GetComponent<InputSystemUIInputModule>().AssignDefaultActions();
            }
            return canvas;
        }

        public static RectTransform Nuevo(string nombre, Transform padre)
        {
            var go = new GameObject(nombre, typeof(RectTransform));
            go.transform.SetParent(padre, false);
            return (RectTransform)go.transform;
        }

        public static void Anclar(RectTransform rt, Vector2 min, Vector2 max, Vector2 offMin, Vector2 offMax)
        {
            rt.anchorMin = min;
            rt.anchorMax = max;
            rt.offsetMin = offMin;
            rt.offsetMax = offMax;
        }

        static Sprite redondeado;

        /// <summary>Rectángulo de esquinas redondeadas (9-slice), generado una vez.</summary>
        static Sprite Redondeado => redondeado ? redondeado : redondeado = CrearRedondeado(32, 10f);

        public static Image Caja(string nombre, Transform padre, Color color, bool redondo = true)
        {
            var img = Nuevo(nombre, padre).gameObject.AddComponent<Image>();
            img.color = color;
            if (redondo)
            {
                img.sprite = Redondeado;
                img.type = Image.Type.Sliced;
            }
            return img;
        }

        /// <summary>Panel flotante tipo cristal: fondo translúcido, borde fino y línea de acento arriba.</summary>
        public static Image Panel(string nombre, Transform padre)
        {
            var img = Caja(nombre, padre, Paleta.Fondo);
            var borde = img.gameObject.AddComponent<Outline>();
            borde.effectColor = Paleta.Borde;
            borde.effectDistance = new Vector2(1f, -1f);
            var acento = Caja("Acento", img.transform, Paleta.Acento, false);
            acento.raycastTarget = false;
            Anclar(acento.rectTransform, new Vector2(0, 1), Vector2.one, new Vector2(14, -2), new Vector2(-14, 0));
            acento.gameObject.AddComponent<LayoutElement>().ignoreLayout = true;
            return img;
        }

        static Sprite CrearRedondeado(int n, float r)
        {
            var tex = new Texture2D(n, n, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp, filterMode = FilterMode.Bilinear };
            var px = new Color32[n * n];
            for (var y = 0; y < n; y++)
            for (var x = 0; x < n; x++)
            {
                // Distancia con signo a un rectángulo redondeado: borde antialiasado de 1 px.
                var cx = Mathf.Max(Mathf.Abs(x + 0.5f - n / 2f) - (n / 2f - r), 0f);
                var cy = Mathf.Max(Mathf.Abs(y + 0.5f - n / 2f) - (n / 2f - r), 0f);
                var d = Mathf.Sqrt(cx * cx + cy * cy) - r;
                px[y * n + x] = new Color32(255, 255, 255, (byte)(Mathf.Clamp01(0.5f - d) * 255));
            }
            tex.SetPixels32(px);
            tex.Apply(false, true);
            var b = r + 2f;
            return Sprite.Create(tex, new Rect(0, 0, n, n), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(b, b, b, b));
        }

        public static TextMeshProUGUI Texto(Transform padre, float tamano, float alto = -1)
        {
            var t = Nuevo("Texto", padre).gameObject.AddComponent<TextMeshProUGUI>();
            t.fontSize = tamano;
            t.color = Paleta.Texto;
            t.richText = true;
            t.raycastTarget = false;
            if (alto > 0) Alto(t, alto);
            return t;
        }

        public static void Alto(Component c, float alto)
        {
            if (!c.TryGetComponent<LayoutElement>(out var le)) le = c.gameObject.AddComponent<LayoutElement>();
            le.minHeight = le.preferredHeight = alto;
        }

        public static Button Boton(Transform padre, string texto, Action alPulsar, out TextMeshProUGUI etiqueta)
        {
            var img = Caja("Boton", padre, Color.white);
            var b = img.gameObject.AddComponent<Button>();
            b.targetGraphic = img;
            var colores = b.colors;
            colores.normalColor = new Color(0.00f, 0.52f, 0.72f);
            colores.highlightedColor = new Color(0.08f, 0.66f, 0.88f);
            colores.pressedColor = new Color(0.00f, 0.40f, 0.56f);
            colores.selectedColor = colores.normalColor;
            colores.disabledColor = new Color(0.16f, 0.19f, 0.24f);
            colores.fadeDuration = 0.08f;
            b.colors = colores;
            b.onClick.AddListener(() => alPulsar());

            etiqueta = Texto(img.transform, 19);
            etiqueta.fontStyle = FontStyles.Bold;
            etiqueta.alignment = TextAlignmentOptions.Center;
            etiqueta.text = texto;
            Anclar(etiqueta.rectTransform, Vector2.zero, Vector2.one, Vector2.zero, Vector2.zero);
            return b;
        }
    }
}
