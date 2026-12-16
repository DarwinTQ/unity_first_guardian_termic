using System;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MQTTnet;
using MQTTnet.Client;
using TermicGuard.Config;

namespace TermicGuard.Servicios
{
    public readonly struct MensajeMqtt
    {
        public readonly string Topico;
        public readonly string Contenido;
        public MensajeMqtt(string topico, string contenido) { Topico = topico; Contenido = contenido; }
    }

    /// <summary>
    /// Suscriptor MQTT de solo lectura: este cliente NO publica nunca (no existe código de publicación).
    /// Los mensajes llegan en un hilo de MQTTnet y se encolan; el hilo principal los vacía en Update.
    /// Reconexión automática alternando WebSocket (9001) y TCP (1883).
    /// </summary>
    public sealed class ServicioMqtt : IDisposable
    {
        readonly string host;
        readonly int puertoWs, puertoTcp;
        readonly bool preferirWs;
        readonly string[] topicos;
        readonly ConcurrentQueue<MensajeMqtt> cola = new ConcurrentQueue<MensajeMqtt>();
        readonly CancellationTokenSource cts = new CancellationTokenSource();
        IMqttClient cliente;

        volatile bool conectado;
        volatile string transporte = "";
        volatile string ultimoError = "";
        public bool Conectado => conectado;
        public string Transporte => transporte;
        public string UltimoError => ultimoError;

        public ServicioMqtt(AjustesTermicGuard a)
        {
            host = a.host;
            puertoWs = a.puertoWebSocket;
            puertoTcp = a.puertoTcp;
            preferirWs = a.preferirWebSocket;
            var p = a.prefijoTopicos;
            topicos = new[] { p + "telemetria/+", p + "reportado/+", p + "estado/+", p + "edge/estado" };
        }

        public void Iniciar()
        {
            cliente = new MqttFactory().CreateMqttClient();
            cliente.ApplicationMessageReceivedAsync += e =>
            {
                var seg = e.ApplicationMessage.PayloadSegment;
                var texto = seg.Count == 0 ? "" : Encoding.UTF8.GetString(seg.Array, seg.Offset, seg.Count);
                cola.Enqueue(new MensajeMqtt(e.ApplicationMessage.Topic, texto));
                return Task.CompletedTask;
            };
            _ = Task.Run(() => Bucle(cts.Token));
        }

        public bool Sacar(out MensajeMqtt m) => cola.TryDequeue(out m);

        async Task Bucle(CancellationToken ct)
        {
            var ws = preferirWs;
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!cliente.IsConnected)
                    {
                        conectado = false;
                        var b = new MqttClientOptionsBuilder()
                            .WithClientId(("unity-twin-" + Guid.NewGuid().ToString("N")).Substring(0, 23))
                            .WithCleanSession()
                            .WithKeepAlivePeriod(TimeSpan.FromSeconds(15))
                            .WithTimeout(TimeSpan.FromSeconds(5));
                        b = ws
                            ? b.WithWebSocketServer(o => o.WithUri($"ws://{host}:{puertoWs}/mqtt"))
                            : b.WithTcpServer(host, puertoTcp);
                        await cliente.ConnectAsync(b.Build(), ct);

                        var sub = new MqttClientSubscribeOptionsBuilder();
                        foreach (var t in topicos) sub.WithTopicFilter(f => f.WithTopic(t));
                        await cliente.SubscribeAsync(sub.Build(), ct);

                        transporte = ws ? "WebSocket" : "TCP";
                        ultimoError = "";
                        conectado = true;
                    }
                    await Task.Delay(1000, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    conectado = false;
                    ultimoError = ex.Message;
                    ws = !ws;
                    try { await Task.Delay(3000, ct); }
                    catch (OperationCanceledException) { break; }
                }
            }
        }

        public void Dispose()
        {
            cts.Cancel();
            cliente?.Dispose();
        }
    }
}
