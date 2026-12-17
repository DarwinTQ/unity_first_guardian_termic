using System;
using System.Linq;
using NUnit.Framework;
using TermicGuard.Datos;
using TermicGuard.Twin;

namespace TermicGuard.Tests
{
    public class PruebasCalculoSync
    {
        static EstadoReportado Rep(bool relay, int version) => new EstadoReportado { Relay = relay, Version = version };
        static EstadoDeseado Des(bool relay, int version) => new EstadoDeseado { Relay = relay, Version = version };

        [Test] public void NodoCaido_EsOffline() =>
            Assert.AreEqual(SyncStatus.OFFLINE, CalculoSync.Calcular(true, Rep(true, 1), Des(true, 1)));

        [Test] public void SinDeseadoNiReportado_EsPending() =>
            Assert.AreEqual(SyncStatus.PENDING, CalculoSync.Calcular(false, null, null));

        [Test] public void SinDeseadoConReportado_EsSynced() =>
            Assert.AreEqual(SyncStatus.SYNCED, CalculoSync.Calcular(false, Rep(false, 0), null));

        [Test] public void SinReportado_EsPending() =>
            Assert.AreEqual(SyncStatus.PENDING, CalculoSync.Calcular(false, null, Des(true, 1)));

        [Test] public void VersionReportadaAtrasada_EsPending() =>
            Assert.AreEqual(SyncStatus.PENDING, CalculoSync.Calcular(false, Rep(true, 2), Des(true, 3)));

        [Test] public void MismaVersionMismoRelay_EsSynced() =>
            Assert.AreEqual(SyncStatus.SYNCED, CalculoSync.Calcular(false, Rep(true, 3), Des(true, 3)));

        [Test] public void VersionPosteriorMismoRelay_EsSynced() =>
            Assert.AreEqual(SyncStatus.SYNCED, CalculoSync.Calcular(false, Rep(false, 4), Des(false, 3)));

        [Test] public void RelayDistinto_EsDiverged() =>
            Assert.AreEqual(SyncStatus.DIVERGED, CalculoSync.Calcular(false, Rep(true, 3), Des(false, 3)));
    }

    public class PruebasActivo
    {
        static readonly DateTime Ahora = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

        [Test] public void OnlineConLecturaReciente_EsActivo() =>
            Assert.AreEqual(EstadoVisual.Activo, CalculoSync.Visual("online", Ahora.AddSeconds(-19), Ahora, 20));

        [Test] public void OnlineSinLecturaEn20s_EsSinSenal() =>
            Assert.AreEqual(EstadoVisual.SinSenal, CalculoSync.Visual("online", Ahora.AddSeconds(-21), Ahora, 20));

        [Test] public void OnlineSinNingunaLectura_EsSinSenal() =>
            Assert.AreEqual(EstadoVisual.SinSenal, CalculoSync.Visual("online", null, Ahora, 20));

        [Test] public void LwtDesconocidoConLectura_EsSinSenal() =>
            Assert.AreEqual(EstadoVisual.SinSenal, CalculoSync.Visual(null, Ahora.AddSeconds(-1), Ahora, 20));

        [Test] public void LwtOffline_EsOfflineAunqueHayaLectura() =>
            Assert.AreEqual(EstadoVisual.Offline, CalculoSync.Visual("offline", Ahora.AddSeconds(-1), Ahora, 20));
    }

    public class PruebasParseo
    {
        const string TwinsJson = @"[
          {""twin_id"":""esp32-aabbccddeeff"",
           ""reported_state"":{""relay"":true,""version"":3,""cmd_id"":""c-1"",""seq"":42,""temp1"":36.5,""temp2"":41.2,""origen"":""edge"",""extra"":1},
           ""desired_state"":{""relay"":false,""version"":3},
           ""sync_status"":""DIVERGED"",
           ""ultimo_comando"":{""cmd_id"":""c-1"",""t_command"":""2026-01-01T12:00:00Z"",""t_sync"":""2026-01-01T12:00:01Z"",""t_conv_ms"":812.5}},
          {""twin_id"":""esp32-112233445566"",""reported_state"":null,""desired_state"":null,""sync_status"":""PENDING"",""ultimo_comando"":null}
        ]";

        [Test]
        public void Twins_SeParseanConDeseadoNulo()
        {
            var twins = JsonTG.LeerLista<TwinNodo>(TwinsJson);
            Assert.AreEqual(2, twins.Count);
            var a = twins[0];
            Assert.AreEqual("esp32-aabbccddeeff", a.TwinId);
            Assert.IsTrue(a.Reportado.Relay);
            Assert.AreEqual(3, a.Reportado.Version);
            Assert.AreEqual(42, a.Reportado.Seq);
            Assert.AreEqual(41.2f, a.Reportado.Temp2.Value, 1e-4);
            Assert.AreEqual("edge", a.Reportado.Origen);
            Assert.IsFalse(a.Deseado.Relay);
            Assert.AreEqual(SyncStatus.DIVERGED, a.Sync);
            Assert.AreEqual(812.5, a.UltimoComando.TConvMs.Value, 1e-9);
            Assert.AreEqual("2026-01-01T12:00:00Z", a.UltimoComando.TComando);
            Assert.IsNull(twins[1].Deseado);
            Assert.IsNull(twins[1].Reportado);
            Assert.AreEqual(SyncStatus.PENDING, twins[1].Sync);
        }

        [Test]
        public void SyncDesconocido_NoRompeElParseo() =>
            Assert.IsNull(JsonTG.Leer<TwinNodo>(@"{""twin_id"":""x"",""sync_status"":""RARO""}").Sync);

        [TestCase("2026-01-01T12:00:00Z")]
        [TestCase("2026-01-01T12:00:00")]
        [TestCase("2026-01-01T12:00:00.000000")]
        [TestCase("2026-01-01T12:00:00+00:00")]
        public void Lecturas_FechaIsoSiempreUtc(string fecha)
        {
            var json = $@"[{{""dispositivo"":""esp32-a"",""sensor1"":33.1,""sensor2"":34.2,""fecha"":""{fecha}"",""rssi"":-61,""seq"":7,""relay"":false,""n"":3}}]";
            var l = JsonTG.LeerLista<Lectura>(json).Single();
            Assert.AreEqual(DateTimeKind.Utc, l.Fecha.Value.Kind);
            Assert.AreEqual(new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc), l.Fecha.Value);
            Assert.AreEqual(-61, l.Rssi);
            Assert.AreEqual(3, l.N);
        }

        [Test]
        public void Dispositivos_SeParsean()
        {
            var d = JsonTG.LeerLista<Dispositivo>(@"[{""dispositivo"":""esp32-a"",""estado"":""online"",""vista_por_ultima_vez"":""2026-01-01T12:00:00Z"",
                ""ultima_lectura"":{""sensor1"":35.0,""sensor2"":36.5,""fecha"":""2026-01-01T11:59:58Z""}}]").Single();
            Assert.AreEqual("online", d.Estado);
            Assert.AreEqual(36.5f, d.UltimaLectura.Sensor2.Value, 1e-4);
        }

        [Test]
        public void Telemetria_SeParsea()
        {
            var l = JsonTG.Leer<Lectura>(@"{""dispositivo"":""esp32-a"",""sensor1"":40.5,""sensor2"":33,""rssi"":-70,""uptime_ms"":123456,""seq"":9,""boot_id"":""b1"",""relay"":true}");
            Assert.AreEqual(40.5f, l.Sensor1.Value, 1e-4);
            Assert.AreEqual(123456, l.UptimeMs);
            Assert.IsNull(l.Fecha);
        }

        [Test]
        public void Historial_AceptaArregloUObjetoEnvoltorio()
        {
            const string item = @"{""cmd_id"":""c-9"",""t_command"":1767268800000,""t_conv_ms"":900}";
            Assert.AreEqual("c-9", JsonTG.LeerLista<Comando>($"[{item}]").Single().CmdId);
            var envuelto = JsonTG.LeerLista<Comando>($@"{{""nodo"":""x"",""historial"":[{item}]}}").Single();
            Assert.AreEqual("1767268800000", envuelto.TComando);
        }
    }

    public class PruebasRegistro
    {
        static readonly DateTime T0 = new DateTime(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
        static RegistroNodos Nuevo() => new RegistroNodos("termic_guard/", 120, 20);

        [Test]
        public void VentanaDeLecturas_TopeDe120()
        {
            var r = Nuevo();
            for (var i = 0; i < 130; i++)
                r.AplicarMensajeMqtt("termic_guard/telemetria/esp32-a", $@"{{""sensor1"":33,""sensor2"":34,""seq"":{i}}}", T0.AddSeconds(i * 5));
            var lecturas = r.Lecturas("esp32-a");
            Assert.AreEqual(120, lecturas.Count);
            Assert.AreEqual(10, lecturas[0].Seq);
            Assert.AreEqual(129, lecturas[119].Seq);
        }

        [Test]
        public void Fusionar_RespetaTopeYNoDuplicaPorSeq()
        {
            var v = new VentanaLecturas(120);
            v.Agregar(new Lectura { Seq = 200, Fecha = T0.AddSeconds(1001) }); // misma lectura que llegó por REST
            v.Agregar(new Lectura { Seq = 201, Fecha = T0.AddSeconds(1006) });
            v.Fusionar(Enumerable.Range(0, 201).Select(i => new Lectura { Seq = i, Fecha = T0.AddSeconds(i * 5) }).ToList());
            Assert.AreEqual(120, v.Items.Count);
            Assert.AreEqual(201, v.Items[119].Seq);
            Assert.AreEqual(200, v.Items[118].Seq);
        }

        [Test]
        public void NodoDesconocido_SeCreaConElPrimerMensaje_IdDelTopico()
        {
            var r = Nuevo();
            string creado = null;
            r.NodoAgregado += e => creado = e.Id;
            Assert.IsTrue(r.AplicarMensajeMqtt("termic_guard/telemetria/esp32-001122", @"{""dispositivo"":""otro"",""sensor1"":36}", T0));
            Assert.AreEqual("esp32-001122", creado);
            Assert.AreEqual(36f, r.Obtener("esp32-001122").T1);
            Assert.IsNull(r.Obtener("otro"));
        }

        [Test]
        public void ReportadoPorMqtt_RecalculaSyncSinEsperarRest()
        {
            var r = Nuevo();
            r.AplicarTwin(JsonTG.Leer<TwinNodo>(@"{""twin_id"":""n1"",""reported_state"":{""relay"":false,""version"":1},
                ""desired_state"":{""relay"":true,""version"":2},""sync_status"":""PENDING""}"));
            Assert.AreEqual(SyncStatus.PENDING, r.Obtener("n1").Sync);

            r.AplicarMensajeMqtt("termic_guard/reportado/n1", @"{""relay"":true,""version"":2,""seq"":5,""origen"":""edge""}", T0);
            Assert.AreEqual(SyncStatus.SYNCED, r.Obtener("n1").Sync);

            // Un REST atrasado (versión 1) no pisa el ack que ya llegó por MQTT.
            r.AplicarTwin(JsonTG.Leer<TwinNodo>(@"{""twin_id"":""n1"",""reported_state"":{""relay"":false,""version"":1},
                ""desired_state"":{""relay"":true,""version"":2},""sync_status"":""PENDING""}"));
            Assert.AreEqual(SyncStatus.SYNCED, r.Obtener("n1").Sync);

            r.AplicarMensajeMqtt("termic_guard/reportado/n1", @"{""relay"":false,""version"":2,""seq"":6,""origen"":""local""}", T0);
            Assert.AreEqual(SyncStatus.DIVERGED, r.Obtener("n1").Sync);
        }

        [Test]
        public void LwtOffline_PoneOfflineYActivoRequiereLecturaReciente()
        {
            var r = Nuevo();
            r.AplicarMensajeMqtt("termic_guard/estado/n1", "online", T0);
            r.AplicarMensajeMqtt("termic_guard/telemetria/n1", @"{""sensor1"":35}", T0);
            var e = r.Obtener("n1");
            Assert.AreEqual(EstadoVisual.Activo, r.Visual(e, T0.AddSeconds(10)));
            Assert.AreEqual(EstadoVisual.SinSenal, r.Visual(e, T0.AddSeconds(25)));

            r.AplicarMensajeMqtt("termic_guard/estado/n1", "offline", T0.AddSeconds(40));
            e = r.Obtener("n1");
            Assert.AreEqual(EstadoVisual.Offline, r.Visual(e, T0.AddSeconds(40)));
            Assert.AreEqual(SyncStatus.OFFLINE, e.Sync);
        }

        [Test]
        public void PayloadRoto_SeIgnoraSinExcepcion()
        {
            var r = Nuevo();
            Assert.IsFalse(r.AplicarMensajeMqtt("termic_guard/telemetria/n1", "{no es json", T0));
            Assert.IsFalse(r.AplicarMensajeMqtt("otro/telemetria/n1", "{}", T0));
            Assert.IsFalse(r.AplicarMensajeMqtt("termic_guard/edge/estado", "{no es json", T0));
            Assert.IsNull(r.Edge);
        }

        [Test]
        public void EstadoEdge_SeParseaYCaducaSinMensajesNuevos()
        {
            var r = Nuevo();
            Assert.IsFalse(r.EdgeVivo(T0));
            Assert.IsTrue(r.AplicarMensajeMqtt("termic_guard/edge/estado",
                @"{""edge_id"":""edge-01"",""backend_ok"":false,""buffer_pendientes"":42,""r_trafico"":0.872,""duplicados_filtrados"":64,""descartes"":{""duplicado"":64}}", T0));
            Assert.IsFalse(r.Edge.BackendOk);
            Assert.AreEqual(42, r.Edge.BufferPendientes);
            Assert.AreEqual(0.872, r.Edge.RTrafico.Value, 1e-9);
            Assert.IsTrue(r.EdgeVivo(T0.AddSeconds(9)));
            Assert.IsFalse(r.EdgeVivo(T0.AddSeconds(11)));
        }

        [Test]
        public void LecturaRepetida_NoSeDuplica_YOtroArranqueSi()
        {
            var r = Nuevo();
            const string a = @"{""sensor1"":33,""seq"":1,""boot_id"":7}", b = @"{""sensor1"":33,""seq"":1,""boot_id"":8}";
            r.AplicarMensajeMqtt("termic_guard/telemetria/n1", a, T0);
            r.AplicarMensajeMqtt("termic_guard/telemetria/n1", a, T0.AddSeconds(1));
            r.AplicarMensajeMqtt("termic_guard/telemetria/n1", b, T0.AddSeconds(2));
            Assert.AreEqual(2, r.Lecturas("n1").Count);
        }

        [Test]
        public void LecturaDelBufferDelNodo_ConservaSuHora()
        {
            var r = Nuevo();
            r.AplicarMensajeMqtt("termic_guard/telemetria/n1", @"{""sensor1"":33,""seq"":1,""boot_id"":7,""retraso_ms"":90000}", T0);
            Assert.AreEqual(T0.AddSeconds(-90), r.Lecturas("n1")[0].Fecha);
        }
    }
}

namespace TermicGuard.Tests
{
    public class PruebasSala
    {
        [Test] public void SalaVacia_TieneTamanoMinimo() =>
            Assert.AreEqual(new UnityEngine.Vector2(14f, 12f), TermicGuard.Twin.SalaDatos.Dimensiones(0f, 0f));

        [Test] public void SalaCrece_ConMargenAlrededorDeLaRejilla() =>
            Assert.AreEqual(new UnityEngine.Vector2(26f, 20f), TermicGuard.Twin.SalaDatos.Dimensiones(20f, 13f));
    }
}
