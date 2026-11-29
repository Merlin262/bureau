using Bureau.Infra;
using Bureau.Push;
using Microsoft.Extensions.Options;

namespace Bureau.Modules;

/// <summary>
/// Desliga o servidor quando o processador fica no limite (padrão 90 °C) ou acima por tempo demais
/// (padrão 30 s contínuos; um pico isolado não desliga). Antes de desligar: registra no journal (log
/// crítico + motivo no próprio "systemctl poweroff --message"), grava DataDir/thermal-shutdown.json,
/// dispara um alerta crítico (histórico + outbox) e espera alguns segundos pela entrega do push.
/// O desligamento usa o mesmo caminho dos botões da interface: systemctl com o polkit do install.sh.
/// </summary>
public sealed class ThermalGuard
{
    static readonly TimeSpan RetryAfterFailure = TimeSpan.FromMinutes(5);

    readonly EventHub _hub;
    readonly AlertEngine _alerts;
    readonly AlertOutbox _outbox;
    readonly IOptionsMonitor<BureauOptions> _opts;
    readonly ILogger<ThermalGuard> _log;
    readonly TimeProvider _time;
    readonly Func<string, Task<ProcResult>> _powerOff;
    readonly string _path;
    readonly Lock _lock = new();

    DateTime? _hotSince;
    DateTime _retryAt = DateTime.MinValue;
    bool _shuttingDown;
    ThermalEvent? _last;

    /// <summary>Quanto esperar a outbox entregar o alerta antes de desligar (a internet pode estar fora).</summary>
    internal TimeSpan DeliveryWait { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>Desligamento em andamento (para os testes aguardarem).</summary>
    internal Task? Shutdown { get; private set; }

    public ThermalGuard(EventHub hub, AlertEngine alerts, AlertOutbox outbox, IOptionsMonitor<BureauOptions> opts,
        ILogger<ThermalGuard> log, TimeProvider? time = null, Func<string, Task<ProcResult>>? powerOff = null)
    {
        _hub = hub;
        _alerts = alerts;
        _outbox = outbox;
        _opts = opts;
        _log = log;
        _time = time ?? TimeProvider.System;
        _powerOff = powerOff ?? PowerOffAsync;
        _path = Path.Combine(opts.CurrentValue.DataDir, "thermal-shutdown.json");
        _last = JsonFile.Load(_path, AppJson.Default.ThermalEvent);

        // Primeira subida depois de um desligamento por temperatura: avisa uma única vez.
        if (_last is { Notified: false, Error: null })
        {
            _log.LogWarning("Servidor religado após desligamento por temperatura em {At:u} ({Temp:0.#} °C)",
                DateTimeOffset.FromUnixTimeMilliseconds(_last.Ts), _last.TempC);
            _alerts.OnThermalRecovered(_last);
            _last = _last with { Notified = true };
            Save(_last);
        }
        Publish();
    }

    ThermalShutdownOptions O => _opts.CurrentValue.ThermalShutdown;

    DateTime Now => _time.GetUtcNow().UtcDateTime;

    /// <summary>Chamado a cada amostra do SystemMonitor (1 s).</summary>
    public void OnSystem(SystemSnapshot s)
    {
        var o = O;
        var now = Now;
        lock (_lock)
        {
            if (_shuttingDown) return;
            var before = _hotSince;
            // Sem leitura do sensor não há como saber: nunca desliga às cegas.
            if (!o.Enabled || s.TempC is not { } t || t < o.Celsius) _hotSince = null;
            else
            {
                _hotSince ??= now;
                if (now - _hotSince >= TimeSpan.FromSeconds(Math.Max(0, o.Seconds)) && now >= _retryAt)
                    Begin(t, o, (int)Math.Round((now - _hotSince.Value).TotalSeconds));
            }
            if (before != _hotSince) Publish();
        }
    }

    /// <summary>Com o lock.</summary>
    void Begin(double tempC, ThermalShutdownOptions o, int seconds)
    {
        _shuttingDown = true;
        var reason = $"Desligamento automático por temperatura: processador a {tempC:0.#} °C, " +
                     $"acima do limite de {o.Celsius} °C há {seconds} s (BUREAU ThermalShutdown)";
        // Vai para o journal (stdout do bureau.service) e para o OpenTelemetry, se configurado.
        _log.LogCritical("{Reason}", reason);

        _last = new ThermalEvent(_time.GetUtcNow().ToUnixTimeMilliseconds(), Math.Round(tempC, 1), o.Celsius, seconds, false);
        Save(_last);
        _alerts.OnThermalShutdown(tempC, o.Celsius, seconds);
        Publish();
        Shutdown = Task.Run(() => RunAsync(reason));
    }

    async Task RunAsync(string reason)
    {
        await WaitForDeliveryAsync();
        ProcResult r;
        try { r = await _powerOff(reason); }
        catch (Exception e) { r = new ProcResult(-1, "", e.Message); }
        if (r.Ok) return; // o systemd encerra o processo daqui a pouco

        var error = string.IsNullOrWhiteSpace(r.Message) ? $"código {r.Code}" : r.Message;
        _log.LogError("Desligamento por temperatura falhou: {Error}", error);
        lock (_lock)
        {
            _last = _last! with { Notified = true, Error = error };
            Save(_last);
            _shuttingDown = false;
            _retryAt = Now + RetryAfterFailure;
            _alerts.OnThermalShutdownFailed(error);
            Publish();
        }
    }

    /// <summary>Dá à outbox alguns segundos para entregar o alerta; se não sair, ele fica gravado e vai depois do boot.</summary>
    async Task WaitForDeliveryAsync()
    {
        var until = DateTime.UtcNow + DeliveryWait;
        while (DateTime.UtcNow < until && _outbox.Pending.Any(i => i.Alert.Title == AlertEngine.ThermalShutdownTitle))
            await Task.Delay(250);
    }

    static async Task<ProcResult> PowerOffAsync(string reason)
    {
        if (!OperatingSystem.IsLinux()) return new ProcResult(0, "Simulado: desligamento por temperatura", "");
        // --message: o systemd grava o motivo no journal junto com a mensagem padrão de desligamento.
        return await Proc.RunAsync("systemctl", ["--no-ask-password", "poweroff", $"--message={reason}"], 30_000);
    }

    void Save(ThermalEvent e)
    {
        try { JsonFile.Save(_path, e, AppJson.Default.ThermalEvent); }
        catch (Exception ex) { _log.LogWarning(ex, "Não foi possível gravar {Path}", _path); }
    }

    void Publish()
    {
        var o = O;
        long? since = _hotSince is { } h ? new DateTimeOffset(h, TimeSpan.Zero).ToUnixTimeMilliseconds() : null;
        _hub.Publish("thermal", new ThermalState(o.Enabled, o.Celsius, o.Seconds, since, _shuttingDown, _last), AppJson.Default.ThermalState);
    }
}
