using Bureau.Infra;
using Bureau.Modules;

namespace Bureau.Tests;

public class ThermalGuardTests : IDisposable
{
    readonly Fx _fx = new();

    public void Dispose() => _fx.Dispose();

    string[] Titles() => [.. _fx.Hub.Require("alerts").EnumerateArray().Select(a => a.GetProperty("title").GetString()!)];

    /// <summary>Uma amostra por segundo, como o SystemMonitor.</summary>
    void Feed(double? temp, int seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            _fx.Thermal.OnSystem(Snap.System(temp: temp));
            _fx.Time.Advance(TimeSpan.FromSeconds(1));
        }
    }

    async Task WaitShutdown() => await _fx.Thermal.Shutdown!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

    [Fact]
    public void Pico_isolado_nao_desliga()
    {
        Feed(95, 20);
        Feed(70, 1);   // esfriou: zera a contagem
        Feed(95, 20);
        Assert.Null(_fx.Thermal.Shutdown);
        Assert.Empty(_fx.PowerOffs);
        Assert.Empty(Titles());
    }

    [Fact]
    public async Task Acima_do_limite_por_30_s_avisa_registra_e_desliga()
    {
        Feed(92, 31);
        await WaitShutdown();

        var reason = Assert.Single(_fx.PowerOffs);
        Assert.Contains("Desligamento automático por temperatura", reason);
        Assert.Contains("92 °C", reason);
        Assert.Contains("limite de 90 °C", reason);

        // Alerta crítico no histórico e na outbox (entregue depois do boot se o push não sair a tempo).
        Assert.Equal(["Desligando por temperatura"], Titles());
        var alert = _fx.Hub.Require("alerts")[0];
        Assert.Equal("crit", alert.GetProperty("level").GetString());
        Assert.Contains("92 °C", alert.GetProperty("body").GetString());
        Assert.Contains(_fx.Outbox.Pending, i => i.Alert.Title == AlertEngine.ThermalShutdownTitle);

        // Registro persistente no DataDir (sobrevive ao desligamento).
        var saved = JsonFile.Load(_fx.Dir.File("thermal-shutdown.json"), AppJson.Default.ThermalEvent)!;
        Assert.Equal(92, saved.TempC);
        Assert.Equal(90, saved.Limit);
        Assert.False(saved.Notified);
        Assert.Null(saved.Error);

        var state = _fx.Hub.Require("thermal");
        Assert.True(state.GetProperty("shuttingDown").GetBoolean());

        Feed(95, 60); // já desligando: não repete
        Assert.Single(_fx.PowerOffs);
    }

    [Fact]
    public void Exatamente_no_limite_ainda_nao_desliga_antes_do_tempo()
    {
        Feed(90, 30); // t = 0..29 s
        Assert.Null(_fx.Thermal.Shutdown);
        Feed(90, 1);  // 30 s
        Assert.NotNull(_fx.Thermal.Shutdown);
    }

    [Fact]
    public async Task Limite_e_tempo_configuraveis()
    {
        _fx.Options.ThermalShutdown.Celsius = 80;
        _fx.Options.ThermalShutdown.Seconds = 5;
        Feed(85, 6);
        await WaitShutdown();
        Assert.Contains("limite de 80 °C", Assert.Single(_fx.PowerOffs));
    }

    [Fact]
    public void Desativado_nao_desliga()
    {
        _fx.Options.ThermalShutdown.Enabled = false;
        Feed(99, 120);
        Assert.Null(_fx.Thermal.Shutdown);
        Assert.False(_fx.Hub.Require("thermal").GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public void Sem_leitura_do_sensor_nao_desliga()
    {
        Feed(95, 20);
        Feed(null, 1);
        Feed(95, 20);
        Assert.Null(_fx.Thermal.Shutdown);
    }

    [Fact]
    public async Task Espera_a_outbox_entregar_o_alerta_antes_de_desligar()
    {
        _fx.Thermal.DeliveryWait = TimeSpan.FromSeconds(30);
        Feed(95, 31);
        await Task.Delay(300, TestContext.Current.CancellationToken);
        Assert.Empty(_fx.PowerOffs); // alerta ainda na fila

        await _fx.Outbox.ProcessDueAsync(TestContext.Current.CancellationToken); // sem aparelhos: concluído
        await WaitShutdown();
        Assert.Single(_fx.PowerOffs);
    }

    [Fact]
    public async Task Notificacao_chega_ao_app_antes_de_desligar()
    {
        await using var http = await FakeHttp.StartAsync();
        http.Status("POST /push/celular", 201).Json("POST /", "{}");
        using var fx = new Fx(o => o.Push.NtfyUrl = http.Url + "/bureau");
        fx.Push.Upsert(OutboxTests.WebDevice("celular", http.Url + "/push/celular"));
        await fx.Outbox.StartAsync(TestContext.Current.CancellationToken); // worker de entrega real

        int pushes = -1, ntfy = -1;
        var guard = new ThermalGuard(fx.Hub, fx.Alerts, fx.Outbox, fx.Monitor, Fx.Log<ThermalGuard>(), fx.Time, _ =>
        {
            pushes = http.Count("POST", "/push/celular");
            ntfy = http.Requests.Count(r => r.PathAndQuery == "/");
            return Task.FromResult(new ProcResult(0, "", ""));
        }) { DeliveryWait = TimeSpan.FromSeconds(10) };

        for (var i = 0; i < 31; i++) { guard.OnSystem(Snap.System(temp: 95)); fx.Time.Advance(TimeSpan.FromSeconds(1)); }
        await guard.Shutdown!.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await fx.Outbox.StopAsync(TestContext.Current.CancellationToken);

        // Já tinha saído para o app (Web Push) e para o ntfy quando o poweroff foi chamado.
        Assert.Equal(1, pushes);
        Assert.Equal(1, ntfy);
        var body = http.Requests.Single(r => r.PathAndQuery == "/").Body;
        Assert.Contains("Desligando por temperatura", body);
        Assert.Contains("\"priority\":5", body);
        Assert.Empty(fx.Outbox.Pending);
    }

    [Fact]
    public async Task Falha_no_comando_avisa_e_tenta_de_novo_depois()
    {
        _fx.PowerOffResult = new ProcResult(1, "", "Access denied");
        Feed(95, 31);
        await WaitShutdown();
        Assert.Equal(["Falha ao desligar por temperatura", "Desligando por temperatura"], Titles());
        var saved = JsonFile.Load(_fx.Dir.File("thermal-shutdown.json"), AppJson.Default.ThermalEvent)!;
        Assert.Equal("Access denied", saved.Error);
        Assert.False(_fx.Hub.Require("thermal").GetProperty("shuttingDown").GetBoolean());

        var first = _fx.Thermal.Shutdown;
        Feed(95, 60); // dentro do intervalo de nova tentativa
        Assert.Same(first, _fx.Thermal.Shutdown);

        _fx.PowerOffResult = new ProcResult(0, "", "");
        Feed(95, 5 * 60);
        await WaitShutdown();
        Assert.Equal(2, _fx.PowerOffs.Count);
    }

    [Fact]
    public void Ao_religar_avisa_uma_vez_que_o_desligamento_foi_por_temperatura()
    {
        var path = _fx.Dir.File("thermal-shutdown.json");
        JsonFile.Save(path, new ThermalEvent(1_700_000_000_000, 93.4, 90, 30, false), AppJson.Default.ThermalEvent);

        _ = _fx.Thermal;
        Assert.Equal(["Servidor religado após superaquecimento"], Titles());
        Assert.Contains("93 °C", _fx.Hub.Require("alerts")[0].GetProperty("body").GetString());
        Assert.True(JsonFile.Load(path, AppJson.Default.ThermalEvent)!.Notified);
        Assert.Equal(93.4, _fx.Hub.Require("thermal").GetProperty("last").GetProperty("tempC").GetDouble());

        // Próxima inicialização: já avisado.
        _ = new ThermalGuard(_fx.Hub, _fx.Alerts, _fx.Outbox, _fx.Monitor, Fx.Log<ThermalGuard>(), _fx.Time, _ => throw new InvalidOperationException());
        Assert.Single(Titles());
    }
}
