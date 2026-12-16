using System.IO;
using UnityEngine;

namespace TermicGuard.Config
{
    /// <summary>
    /// Configuración del cliente. Los valores del asset son los de fábrica; si existe
    /// StreamingAssets/termicguard.json, sus campos sobrescriben a estos (sin recompilar).
    /// </summary>
    [CreateAssetMenu(menuName = "TermicGuard/Ajustes", fileName = "AjustesTermicGuard")]
    public sealed class AjustesTermicGuard : ScriptableObject
    {
        public const string ArchivoJson = "termicguard.json";

        [Header("Conexión")]
        public string host = "172.22.229.103";
        public int puertoApi = 8001;
        public int puertoWebSocket = 9001;
        public int puertoTcp = 1883;
        [Tooltip("WebSocket primero (igual que la app Flutter); si falla se alterna con TCP.")]
        public bool preferirWebSocket = true;
        public string prefijoTopicos = "termic_guard/";

        [Header("Reglas")]
        public float intervaloRestS = 5f;
        public float ventanaActivoS = 20f;
        public float umbralAlarmaC = 40f;
        public int maxLecturasPorNodo = 120;

        public string UrlApi => $"http://{host}:{puertoApi}";

        /// <summary>Sobrescribe con StreamingAssets/termicguard.json si existe. Devuelve la ruta usada o null.</summary>
        public string AplicarArchivoExterno()
        {
            var ruta = Path.Combine(Application.streamingAssetsPath, ArchivoJson);
            if (!File.Exists(ruta)) return null;
            JsonUtility.FromJsonOverwrite(File.ReadAllText(ruta), this);
            return ruta;
        }
    }
}
