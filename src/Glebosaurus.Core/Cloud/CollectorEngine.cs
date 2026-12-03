using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Glebosaurus.Core.Config;
using Glebosaurus.Core.Monitoring;
using Glebosaurus.Core.Pairing;
using Microsoft.Extensions.Logging;

namespace Glebosaurus.Core.Cloud;

public sealed record CollectorOptions
{
    /// <summary>Obrót pętli: sprawdzenie, co jest do odczytu. Polecenia (<c>read_now</c>) budzą ją od razu, osobnym sygnałem.</summary>
    public TimeSpan TickInterval { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Co ile nasłuch wszystkich czujników z konfiguracji (słyszenia do przydziału)… Nasłuch rusza w pierwszym obrocie po
    /// upływie tego czasu, więc faktycznie co <c>HearEvery</c> + do jednego <see cref="TickInterval"/> (4,5–5 min). Dwa
    /// kolejne nasłuchy muszą się mieścić w <see cref="SensorLeaseOptions.HeardWithin"/> (10 min) – jeden niesłyszany
    /// nasłuch nie może zerować czekania na wolny czujnik (ARCHITEKTURA.md, „Zależności czasów”).
    /// </summary>
    public TimeSpan HearEvery { get; init; } = TimeSpan.FromMinutes(4);

    /// <summary>…i jak długi. Sparowany czujnik nadaje rzadko (pakiet co kilka–kilkanaście sekund).</summary>
    public TimeSpan HearWindow { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Co ile podsumowanie nasłuchu w dzienniku (ilu czujników słychać, ile pakietów) – do oceny zmian radia, np.
    /// trybu skanu na telefonie, i zasięgu w logu administratora.</summary>
    public TimeSpan HearingSummaryEvery { get; init; } = TimeSpan.FromHours(1);

    /// <summary>
    /// Kolejne odstępy po nieudanych odczytach (ostatni się powtarza), nigdy dłuższe niż zwykły odstęp odczytów czujnika.
    /// Każda nieudana próba, która doszła do połączenia, kosztuje baterię czujnika.
    /// </summary>
    public IReadOnlyList<TimeSpan> RetryDelays { get; init; } =
        [TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)];

    /// <summary>Sesja urwana w trakcie historii czujnika: reszta i stan bieżący po krótkiej przerwie (czujnik właśnie był
    /// połączony do 3 min) – bez liczenia porażki.</summary>
    public TimeSpan IncompleteRetryDelay { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>Zapas dzierżawy na każdy czujnik wcześniej w tej samej kolejce odczytów (odczyt trwa 11–14 s).</summary>
    public TimeSpan PerQueuedSensor { get; init; } = TimeSpan.FromSeconds(20);

    public TimeSpan LogRetryDelay { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Dłuższy log jest obcinany od początku (jak załącznik logu administratora).</summary>
    public int MaxLogCharacters { get; init; } = 5_000_000;
}

/// <summary>
/// Zbieracz (ARCHITEKTURA.md, zasada 14, kawałek d): czyta tylko czujniki, na które ma dzierżawę (z
/// zapasem na nasłuch i kolejkę), co kilka minut słucha wszystkich czujników z konfiguracji (słyszenia do przydziału),
/// zapisuje odczyty do lokalnego bufora (wysyła je <see cref="CloudSync"/>), wykonuje polecenia <c>read_now</c>,
/// <c>release</c> i <c>send_log</c> i raz dziennie wysyła dziennik z poprzedniego dnia (nadawca zrobi z niego log
/// administratora). Alertów nie liczy – to robi nadawca z odczytów wszystkich agentów.
/// </summary>
/// <param name="reader">Odczyt czujników; null razem z <paramref name="listener"/> – agent bez Bluetooth
/// (<see cref="AgentConfig.Bluetooth"/> = false): nie słucha i nie czyta, zlecony odczyt zgłasza jako niewykonalny, a
/// dziennik dnia poprzedniego, <c>send_log</c>, <c>release</c> i sprzątanie bazy działają jak zwykle.</param>
/// <param name="listener">Nasłuch wszystkich czujników (słyszenia do przydziału); null – agent bez Bluetooth.</param>
/// <param name="radio">Radio na wyłączność z parowaniem zdalnym; null – bez parowania (radio zawsze dla zbieracza).</param>
/// <param name="pairing">Parowanie zdalne (polecenie <c>pair</c>); null – agent nie paruje (Android i Linux na razie, bez
/// Bluetooth) i odpowiada na polecenie odmową.</param>
public sealed class CollectorEngine(
    Func<CloudAgentConfig?> config, IMonitorStore store, ISensorReader? reader, ISensorListener? listener,
    SensorLeasePolicy leases, SensorHearingTracker hearing, ICloudApi api, ILogArchive? logs,
    TimeProvider clock, ILogger logger, CollectorOptions? options = null, RadioGate? radio = null, RemotePairing? pairing = null)
{
    /// <summary>Odpowiedź na <c>pair</c> u agenta, który nie paruje zdalnie.</summary>
    public const string NoPairingError = "ten agent nie paruje czujników zdalnie (na razie tylko agent na Windows z Bluetooth)";

    /// <summary>Wynik zleconego odczytu na agencie bez Bluetooth (chmura kieruje odczyt do właściciela dzierżawy, więc
    /// trafia tu tylko wyjątkowo – np. polecenie właściciela wskazujące tego agenta).</summary>
    public const string NoRadioError = "agent bez Bluetooth (\"bluetooth\": false) – nie czyta czujników";

    private readonly bool hasRadio = (reader is null) == (listener is null)
        ? reader is not null
        : throw new ArgumentException("Zbieracz ma radio do odczytu i nasłuchu albo nie ma go wcale (agent bez Bluetooth).", nameof(reader));

    private static readonly TimeSpan UnboundRetryDelay = TimeSpan.FromMinutes(30);

    private readonly CollectorOptions settings = options ?? new();
    private readonly Dictionary<string, Attempt> attempts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Epoch, DateTimeOffset? LatestAt)> cloudChecked = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (long Epoch, DateTimeOffset? LatestAt)> historyChecked = new(StringComparer.Ordinal);
    private readonly Lock gate = new();
    private readonly Dictionary<string, List<long>> requested = new(StringComparer.Ordinal);
    private readonly List<(long Id, JsonObject Result)> unreported = [];
    private TaskCompletionSource wakeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTimeOffset lastHearAt = DateTimeOffset.MinValue;
    private HearingTally tally = new();
    private DateOnly? logUploadedFor;
    private DateTimeOffset logRetryAt = DateTimeOffset.MinValue;
    private DateTimeOffset nextPurgeAt = DateTimeOffset.MinValue;

    // Tylko do migawki stanu dla lokalnego panelu (State); logika zbieracza z nich nie korzysta.
    private readonly Dictionary<string, (DateTimeOffset At, SensorReadFailure Result, string? Error)> lastOutcome = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (int Dbm, DateTimeOffset At)> lastSignal = new(StringComparer.Ordinal);
    private IReadOnlyList<string> readingNow = [];
    private DateTimeOffset? readingSince;
    private DateTimeOffset startedAt;
    private DateTimeOffset? lastCycleAt;
    private (string Message, DateTimeOffset At)? lastCycleError;
    private volatile MonitorRuntimeState state = MonitorRuntimeState.NotStarted;

    private sealed record Attempt(DateTimeOffset NextAttemptAt, int Failures);

    /// <summary>
    /// Migawka stanu dla lokalnego panelu (próby, ponowienia, sygnał, trwający odczyt), bez poczty (tę ma nadawca). Bezpieczna do czytania z innego wątku: podmieniana w całości po każdym kroku.
    /// </summary>
    public MonitorRuntimeState State => state;

    /// <summary>Czy agent ma radio (false – <c>"bluetooth": false</c>: nie słucha, nie czyta, nie ubiega się o czujniki).</summary>
    public bool HasRadio => hasRadio;

    /// <summary>Po zapisaniu nowych odczytów (np. obudzenie synchronizacji).</summary>
    public Action? ReadingsStored { get; set; }

    /// <summary>Po oddaniu czujnika poleceniem (synchronizacja przekaże oddanie od razu).</summary>
    public Action? LeasesChanged { get; set; }

    public void Wake()
    {
        lock (gate) wakeSignal.TrySetResult();
    }

    /// <summary>
    /// Polecenie z chmury. <c>read_now</c> trafia do kolejki najbliższego cyklu (bez względu na odstęp odczytów),
    /// <c>release</c> oddaje czujnik od razu, <c>send_log</c> wysyła dziennik. Wynik idzie do chmury (<c>command_done</c>).
    /// </summary>
    /// <returns>false – polecenie nie jest dla zbieracza (np. <c>report_now</c>, <c>pair</c>).</returns>
    public async Task<bool> HandleCommandAsync(CloudCommand command, CancellationToken cancellationToken)
    {
        var current = config();
        switch (command.Kind)
        {
            case "read_now":
                if (!hasRadio)
                {
                    await ReportAsync(command.Id, Failure(NoRadioError), cancellationToken);
                    return true;
                }
                if (command.Sensor is not { } sensorId || current?.Config.Sensors.Any(s => s.Id == sensorId) != true)
                {
                    await ReportAsync(command.Id, Failure("agent nie zna tego czujnika (wyłączony albo bez danych Tuya)"), cancellationToken);
                    return true;
                }
                lock (gate)
                {
                    if (!requested.TryGetValue(sensorId, out var ids)) requested[sensorId] = ids = [];
                    ids.Add(command.Id);
                    wakeSignal.TrySetResult();
                }
                logger.LogInformation("Polecenie z chmury: odczyt {Sensor} na żądanie.", sensorId);
                return true;

            case "release":
                if (command.Sensor is { } released)
                {
                    leases.Release(released);
                    LeasesChanged?.Invoke();
                    logger.LogInformation("Polecenie z chmury: oddaję czujnik {Sensor}.", released);
                }
                await ReportAsync(command.Id, new JsonObject { ["ok"] = true }, cancellationToken);
                return true;

            case "send_log":
                var day = RequestedDay(command) ?? (current is null ? DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime) : LocalToday(current));
                JsonObject result;
                try
                {
                    result = await UploadLogAsync(day, cancellationToken) is { } size
                        ? new JsonObject { ["ok"] = true, ["day"] = Day(day), ["sizeBytes"] = size }
                        : Failure($"brak dziennika z {Day(day)}");
                }
                catch (CloudApiException e)
                {
                    result = Failure(e.Message);
                }
                await ReportAsync(command.Id, result, cancellationToken);
                return true;

            case "pair":
                if (pairing is null)
                {
                    await ReportAsync(command.Id, Failure(NoPairingError), cancellationToken);
                    return true;
                }
                _ = pairing.StartAsync(command, cancellationToken);
                return true;

            default:
                return false;
        }
    }

    public async Task RunAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await CycleAsync(cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                logger.LogError(e, "Cykl zbieracza zakończył się błędem; kolejna próba za chwilę.");
            }
            try { await WaitAsync(cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { break; }
        }
    }

    /// <summary>Jeden obrót: nasłuch (co kilka minut), odczyty należne i zlecone, dziennik dnia poprzedniego, sprzątanie.</summary>
    public async Task CycleAsync(CancellationToken cancellationToken)
    {
        if (config() is not { } current) return;
        var agent = current.Config;
        if (startedAt == default) startedAt = clock.GetUtcNow();
        try
        {
            await RetryReportsAsync(cancellationToken);

            // Parowanie zdalne trzyma radio – ten obrót bez nasłuchu i odczytów (zlecone odczyty czekają do następnego).
            var radioFree = hasRadio && (radio is null || radio.TryEnter());
            if (hasRadio && !radioFree) logger.LogDebug("Radio zajęte parowaniem – obrót bez nasłuchu i odczytów.");
            try
            {
                if (radioFree && clock.GetUtcNow() - lastHearAt >= settings.HearEvery) await HearAsync(agent, cancellationToken);

                Dictionary<string, List<long>> onRequest;
                lock (gate)
                {
                    if (hasRadio && !radioFree) onRequest = [];
                    else
                    {
                        onRequest = new(requested, StringComparer.Ordinal);
                        requested.Clear();
                    }
                }
                var due = radioFree ? await DueAsync(agent, onRequest, cancellationToken) : [];
                if (due.Count > 0) await ReadAsync(agent, due, onRequest, cancellationToken);
                foreach (var (sensorId, ids) in onRequest.Where(r => due.All(d => d.Id != r.Key)))
                    foreach (var id in ids)
                        await ReportAsync(id, Failure("agent nie ma teraz ważnej dzierżawy tego czujnika"), cancellationToken);
            }
            finally
            {
                if (radioFree && radio is not null) radio.Exit();
            }

            await UploadDailyLogAsync(current, cancellationToken);
            await PurgeAsync(agent, cancellationToken);
            lastCycleAt = clock.GetUtcNow();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            lastCycleError = (e.Message, clock.GetUtcNow());
            throw;
        }
        finally
        {
            readingNow = [];
            readingSince = null;
            Publish(agent);
        }
    }

    /// <summary>Składa nową migawkę stanu z pól zbieracza i podmienia ją w całości (patrz <see cref="State"/>).</summary>
    private void Publish(AgentConfig agent)
    {
        var sensors = new Dictionary<string, SensorRuntimeState>(StringComparer.Ordinal);
        foreach (var sensor in agent.Sensors)
        {
            var hasOutcome = lastOutcome.TryGetValue(sensor.Id, out var outcome);
            var hasSignal = lastSignal.TryGetValue(sensor.Id, out var signal);
            var attempt = attempts.GetValueOrDefault(sensor.Id);
            sensors[sensor.Id] = new(
                hasOutcome ? outcome.At : null, hasOutcome ? outcome.Result : null, hasOutcome ? outcome.Error : null,
                attempt?.Failures ?? 0, attempt?.NextAttemptAt,
                hasSignal ? signal.Dbm : null, hasSignal ? signal.At : null);
        }
        state = new(startedAt == default ? null : startedAt, lastCycleAt, lastCycleError?.Message, lastCycleError?.At,
            readingNow, readingSince, sensors);
    }

    private async Task HearAsync(AgentConfig agent, CancellationToken cancellationToken)
    {
        lastHearAt = clock.GetUtcNow();
        if (agent.Sensors.Count == 0) return;
        IReadOnlyList<HeardSensor> heard;
        try
        {
            heard = await listener!.HearAsync(agent.Sensors, settings.HearWindow, cancellationToken);
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Nasłuch BLE (kto słyszy które czujniki) przerwany błędem: {Error}; kolejna próba za {Minutes} min.",
                e.Message, settings.HearEvery.TotalMinutes);
            tally.Failed++;
            SummarizeHearing();
            return;
        }
        foreach (var sensor in heard)
        {
            hearing.RecordHeard(sensor.SensorId, sensor.Rssi);
            if (sensor.Rssi is { } rssi) lastSignal[sensor.SensorId] = (rssi, lastHearAt);
        }
        logger.LogDebug("Nasłuch: słyszę {Heard} z {Count} czujników.", heard.Count, agent.Sensors.Count);
        tally.Hearings++;
        tally.Heard += heard.Count;
        tally.Packets += heard.Sum(h => h.Packets);
        tally.Sensors = agent.Sensors.Count;
        tally.Fewest = Math.Min(tally.Fewest, heard.Count);
        SummarizeHearing();
    }

    /// <summary>Raz na <see cref="CollectorOptions.HearingSummaryEvery"/> – podsumowanie nasłuchów do dziennika.</summary>
    private void SummarizeHearing()
    {
        tally.Since ??= lastHearAt;
        var span = lastHearAt - tally.Since.Value;
        if (span < settings.HearingSummaryEvery) return;
        if (tally.Hearings > 0)
            logger.LogInformation("Nasłuch za ostatnie {Minutes} min: nasłuchów {Hearings} (po {Window} s), słyszanych czujników średnio {Average} z {Sensors} " +
                "(najmniej {Fewest}), pakietów na słyszany czujnik średnio {Packets}{Failures}.",
                (int)Math.Round(span.TotalMinutes), tally.Hearings, (int)settings.HearWindow.TotalSeconds, Decimal((double)tally.Heard / tally.Hearings),
                tally.Sensors, tally.Fewest, tally.Heard > 0 ? Decimal((double)tally.Packets / tally.Heard) : "–",
                tally.Failed > 0 ? $", przerwanych błędem {tally.Failed}" : "");
        else
            logger.LogWarning("Nasłuch za ostatnie {Minutes} min: wszystkie {Failed} nasłuchy przerwane błędem.", (int)Math.Round(span.TotalMinutes), tally.Failed);
        tally = new() { Since = lastHearAt };
    }

    private static string Decimal(double value) => value.ToString("0.0", CultureInfo.InvariantCulture).Replace('.', ',');

    /// <summary>Liczniki nasłuchów od ostatniego podsumowania.</summary>
    private sealed class HearingTally
    {
        public DateTimeOffset? Since;
        public int Hearings, Failed, Heard, Packets, Sensors;
        public int Fewest = int.MaxValue;
    }

    /// <summary>
    /// Do odczytu: czujniki z dzierżawą ważną co najmniej na odczyt, nasłuch i kolejkę przed nimi; zlecone – od razu,
    /// pozostałe – po odstępie odczytów i bez wstrzymania po porażkach.
    /// </summary>
    private async Task<List<SensorConfig>> DueAsync(AgentConfig agent, IReadOnlyDictionary<string, List<long>> onRequest,
        CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        var due = new List<SensorConfig>();
        foreach (var sensor in agent.Sensors)
        {
            var requested = onRequest.ContainsKey(sensor.Id);
            if (!requested && attempts.TryGetValue(sensor.Id, out var attempt) && attempt.NextAttemptAt > now) continue;
            // Najpierw dzierżawa (w pamięci) – baza tylko dla czujników, które ten agent w ogóle może czytać.
            if (!leases.CanRead(sensor.Id, TimeSpan.FromSeconds(agent.ScanWindowSeconds) + settings.PerQueuedSensor * due.Count)) continue;
            if (!requested)
            {
                var interval = Interval(agent, sensor);
                var latest = await store.GetLatestAsync(sensor.Id, cancellationToken);
                if (latest is not null && now - latest.At < interval) continue;
                if (await LatestInCloudAsync(sensor, interval, now, cancellationToken) is { } cloudAt && now - cloudAt < interval) continue;
            }
            due.Add(sensor);
        }
        return due;
    }

    /// <summary>
    /// Ostatni odczyt czujnika w chmurze – sprawdzany raz na epokę dzierżawy (przejęcie od innego agenta albo start agenta):
    /// poprzedni właściciel mógł czytać przed chwilą, a jego odczyt nie dotarł jeszcze przez kopię odczytów (albo ten agent
    /// kopii nie ma – bez sekcji <c>web</c>). Bez tego nowy właściciel łączyłby się z czujnikiem zaraz po poprzednim. Bez
    /// sieci – null: odczyt według lokalnej bazy, jak bez sprawdzenia.
    /// </summary>
    private async Task<DateTimeOffset?> LatestInCloudAsync(SensorConfig sensor, TimeSpan interval, DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (leases.Epoch(sensor.Id) is not { } epoch) return null;
        if (cloudChecked.TryGetValue(sensor.Id, out var known) && known.Epoch == epoch) return known.LatestAt;
        DateTimeOffset? latestAt;
        try
        {
            // Kilka minut „w przyszłość” – zegar poprzedniego właściciela bywa odrobinę przed zegarem tego agenta.
            var recent = await api.ReadingsRangeAsync([sensor.Id], now - interval, now + TimeSpan.FromMinutes(10), cancellationToken);
            latestAt = recent.Count > 0 ? recent.Max(r => r.At) : null;
        }
        catch (CloudApiException e)
        {
            logger.LogWarning("{Sensor}: nie udało się sprawdzić w chmurze ostatniego odczytu przejętego czujnika ({Error}) – czytam według lokalnej bazy.",
                sensor.Name, e.Message);
            return null;
        }
        cloudChecked[sensor.Id] = (epoch, latestAt);
        if (latestAt is { } at && now - at < interval)
            logger.LogInformation("{Sensor}: czujnik przejęty – w chmurze jest odczyt sprzed {Minutes} min, następny po zwykłym odstępie (bez zbędnego połączenia).",
                sensor.Name, Math.Max(0, (int)(now - at).TotalMinutes));
        return latestAt;
    }

    private async Task ReadAsync(AgentConfig agent, IReadOnlyList<SensorConfig> due, IReadOnlyDictionary<string, List<long>> onRequest,
        CancellationToken cancellationToken)
    {
        logger.LogInformation("Odczyt czujników: {Names}.", string.Join(", ", due.Select(s => s.Name)));
        readingNow = [.. due.Select(s => s.Id)];
        readingSince = clock.GetUtcNow();
        Publish(agent);
        var reported = new HashSet<string>(StringComparer.Ordinal);
        var stored = false;
        var historySince = await HistorySinceAsync(due, cancellationToken);
        await foreach (var outcome in reader!.ReadAsync(due, TimeSpan.FromSeconds(agent.ScanWindowSeconds), historySince, cancellationToken))
        {
            var sensor = outcome.Sensor;
            reported.Add(sensor.Id);
            var now = clock.GetUtcNow();
            if (outcome.Failure != SensorReadFailure.NotFound) hearing.RecordHeard(sensor.Id, outcome.SignalDbm);
            if (outcome.SignalDbm is { } dbm) lastSignal[sensor.Id] = (dbm, now);
            foreach (var note in outcome.Notes) logger.LogWarning("{Sensor}: uwaga z sesji czujnika: {Note}", sensor.Name, note);

            JsonObject result;
            if (outcome.Failure == SensorReadFailure.Incomplete)
            {
                // Historia zapisana, stanu bieżącego brak: połączenie działało (bez porażki w dzierżawie), szybko po resztę.
                // Flower Care: ciągły odcinek od ostatniego znanego odczytu – następna sesja zaczyna od jego końca.
                var saved = await StoreEarlierAsync(sensor, outcome, now, cancellationToken);
                stored |= saved > 0;
                attempts[sensor.Id] = new(now + settings.IncompleteRetryDelay, 0);
                var incomplete = $"{outcome.Error ?? "sesja urwana w trakcie historii czujnika"} – zapisano {saved} zaległych pomiarów, reszta i stan bieżący przy następnym połączeniu";
                lastOutcome[sensor.Id] = (now, SensorReadFailure.Error, incomplete);
                hearing.RecordAttempt(sensor.Id, success: true);
                logger.LogInformation("{Sensor}: {Message} (sygnał {Signal}).", sensor.Name, incomplete, SignalStats.Format(outcome.SignalDbm));
                result = Failure(incomplete);
            }
            else if (outcome is { Failure: SensorReadFailure.None, Reading: { HasSoilData: true } reading })
            {
                var earlier = await StoreEarlierAsync(sensor, outcome, now, cancellationToken);
                await store.AddReadingAsync(reading.ToStored(sensor.Id, now), cancellationToken);
                stored = true;
                attempts.Remove(sensor.Id);
                lastOutcome[sensor.Id] = (now, SensorReadFailure.None, null);
                hearing.RecordAttempt(sensor.Id, success: true);
                var extra = reading.LightLux is null && reading.ConductivityMicroSiemens is null ? ""
                    : string.Create(CultureInfo.InvariantCulture, $", światło {reading.LightLux?.ToString() ?? "–"} lx, żyzność {reading.ConductivityMicroSiemens?.ToString() ?? "–"} µS/cm");
                var history = sensor.Model == SensorModel.FlowerCare ? $", z historii czujnika {earlier}" : "";
                logger.LogInformation("{Sensor}: wilgotność {Moisture}%, temperatura {Temperature} °C, bateria {Battery}%{Extra}{History}, sygnał {Signal}.",
                    sensor.Name, reading.MoisturePercent?.ToString(CultureInfo.InvariantCulture) ?? "–",
                    reading.TemperatureCelsius?.ToString("0.0", CultureInfo.InvariantCulture) ?? "–",
                    reading.BatteryPercent?.ToString(CultureInfo.InvariantCulture) ?? "–", extra, history, SignalStats.Format(outcome.SignalDbm));
                result = new JsonObject
                {
                    ["ok"] = true, ["at"] = now.ToString("O", CultureInfo.InvariantCulture), ["moisture"] = reading.MoisturePercent,
                    ["battery"] = reading.BatteryPercent
                };
                if (reading.LightLux is { } light) result["light"] = light;
                if (reading.ConductivityMicroSiemens is { } conductivity) result["conductivity"] = conductivity;
            }
            else
            {
                var error = outcome.Failure switch
                {
                    SensorReadFailure.NotFound => $"nie znaleziono w reklamach BLE w oknie {agent.ScanWindowSeconds} s",
                    SensorReadFailure.Unbound => "czujnik jest niesparowany (np. po resecie przyciskiem) – potrzebne ponowne parowanie",
                    _ => outcome.Error ?? "czujnik nie zgłosił pomiarów"
                };
                RegisterFailure(agent, sensor, now, outcome.Failure == SensorReadFailure.Unbound ? UnboundRetryDelay : null);
                lastOutcome[sensor.Id] = outcome.Failure is SensorReadFailure.NotFound or SensorReadFailure.Unbound
                    ? (now, outcome.Failure, null)
                    : (now, SensorReadFailure.Error, error);
                hearing.RecordAttempt(sensor.Id, success: false);
                if (outcome.Failure == SensorReadFailure.Unbound) logger.LogError("{Sensor}: {Error}.", sensor.Name, error);
                else logger.LogWarning("{Sensor}: {Error} (sygnał {Signal}).", sensor.Name, error, SignalStats.Format(outcome.SignalDbm));
                result = Failure(error);
            }
            if (onRequest.TryGetValue(sensor.Id, out var ids))
                foreach (var id in ids) await ReportAsync(id, result, cancellationToken);
            readingNow = [.. readingNow.Where(id => id != sensor.Id)];
            Publish(agent);
        }

        foreach (var sensor in due.Where(s => !reported.Contains(s.Id)))
        {
            lastOutcome[sensor.Id] = (clock.GetUtcNow(), SensorReadFailure.Error, "warstwa BLE nie zwróciła wyniku");
            RegisterFailure(agent, sensor, clock.GetUtcNow());
            hearing.RecordAttempt(sensor.Id, success: false);
            logger.LogWarning("{Sensor}: warstwa BLE nie zwróciła wyniku.", sensor.Name);
            if (onRequest.TryGetValue(sensor.Id, out var ids))
                foreach (var id in ids) await ReportAsync(id, Failure("warstwa BLE nie zwróciła wyniku"), cancellationToken);
        }
        if (stored) ReadingsStored?.Invoke();
    }

    private static TimeSpan Interval(AgentConfig agent, SensorConfig sensor) =>
        TimeSpan.FromMinutes(sensor.ReadIntervalMinutes ?? agent.ReadIntervalMinutes);

    /// <summary>Zaległe rekordy czujnik kasuje po odebraniu – od razu do bazy; rekord z przyszłości to zły zegar czujnika.</summary>
    private async Task<int> StoreEarlierAsync(SensorConfig sensor, SensorReadOutcome outcome, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var count = 0;
        foreach (var earlier in outcome.Earlier.Where(e => e.At < now))
        {
            await store.AddReadingAsync(earlier.ToStored(sensor.Id, earlier.At), cancellationToken);
            count++;
        }
        return count;
    }

    /// <summary>
    /// Ostatni znany odczyt czujników Flower Care: nowszy z lokalnej bazy (własne odczyty, kopia odczytów innych agentów) i
    /// z chmury (<see cref="CloudHistoryBoundAsync"/>). Czujnik nie kasuje historii, więc sesja bierze tylko rekordy nowsze –
    /// inaczej te same godziny wracałyby przy każdym połączeniu, a po przejęciu czujnika od innego agenta – jego odczyty
    /// drugi raz (czas rekordu liczony w każdej sesji od nowa różni się o ułamki sekundy, więc klucz bazy go nie odrzuci).
    /// </summary>
    private async Task<IReadOnlyDictionary<string, DateTimeOffset>> HistorySinceAsync(IReadOnlyList<SensorConfig> due, CancellationToken cancellationToken)
    {
        var result = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var now = clock.GetUtcNow();
        foreach (var sensor in due.Where(s => s.Model == SensorModel.FlowerCare))
        {
            var since = (await store.GetLatestAsync(sensor.Id, cancellationToken))?.At;
            if (await CloudHistoryBoundAsync(sensor, now, cancellationToken) is { } cloud && (since is null || cloud > since)) since = cloud;
            if (since is { } value) result[sensor.Id] = value;
        }
        return result;
    }

    /// <summary>Tyle wstecz chmura szuka ostatniego odczytu czujnika Flower Care – dłużej niż sięga historia z jednej sesji
    /// (<see cref="Glebosaurus.FlowerCare.FlowerCareHistoryOptions.Default"/>: 240 rekordów godzinnych).</summary>
    public static readonly TimeSpan HistoryLookback = TimeSpan.FromDays(11);

    /// <summary>
    /// Ostatni odczyt czujnika Flower Care w chmurze z <see cref="HistoryLookback"/> – raz na epokę dzierżawy (w czasie
    /// dzierżawy czyta tylko ten agent, więc dalej wystarcza lokalna baza). Bez sieci – null (nie zapamiętane, spróbuje znowu).
    /// </summary>
    private async Task<DateTimeOffset?> CloudHistoryBoundAsync(SensorConfig sensor, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (leases.Epoch(sensor.Id) is not { } epoch) return null;
        if (historyChecked.TryGetValue(sensor.Id, out var known) && known.Epoch == epoch) return known.LatestAt;
        try
        {
            var recent = await api.ReadingsRangeAsync([sensor.Id], now - HistoryLookback, now + TimeSpan.FromMinutes(10), cancellationToken);
            DateTimeOffset? latest = recent.Count > 0 ? recent.Max(r => r.At) : null;
            historyChecked[sensor.Id] = (epoch, latest);
            return latest;
        }
        catch (CloudApiException e)
        {
            logger.LogWarning("{Sensor}: nie udało się sprawdzić w chmurze ostatniego odczytu ({Error}) – historię czujnika biorę od ostatniego odczytu w lokalnej bazie.",
                sensor.Name, e.Message);
            return null;
        }
    }

    /// <summary>Odstęp ponowień z <see cref="CollectorOptions.RetryDelays"/> (2, 5, 10 min), nigdy dłuższy niż zwykły odstęp odczytów.</summary>
    private void RegisterFailure(AgentConfig agent, SensorConfig sensor, DateTimeOffset now, TimeSpan? fixedDelay = null)
    {
        var failures = attempts.TryGetValue(sensor.Id, out var previous) ? previous.Failures + 1 : 1;
        var delay = fixedDelay ?? RetryDelay(failures, Interval(agent, sensor));
        attempts[sensor.Id] = new(now + delay, failures);
    }

    private TimeSpan RetryDelay(int failures, TimeSpan interval)
    {
        var delay = settings.RetryDelays[Math.Clamp(failures - 1, 0, settings.RetryDelays.Count - 1)];
        return delay < interval ? delay : interval;
    }

    /// <summary>Raz dziennie (pierwszy cykl nowego dnia w strefie raportów) – dziennik z całego poprzedniego dnia do chmury.</summary>
    private async Task UploadDailyLogAsync(CloudAgentConfig current, CancellationToken cancellationToken)
    {
        if (logs is null) return;
        var now = clock.GetUtcNow();
        var yesterday = LocalToday(current).AddDays(-1);
        if (logUploadedFor == yesterday || now < logRetryAt) return;
        try
        {
            var size = await UploadLogAsync(yesterday, cancellationToken);
            logUploadedFor = yesterday;
            if (size is { } bytes) logger.LogInformation("Wysłano do chmury dziennik z {Day} ({Size} B po spakowaniu).", Day(yesterday), bytes);
        }
        catch (CloudApiException e)
        {
            logRetryAt = now + settings.LogRetryDelay;
            logger.LogWarning("Nie udało się wysłać dziennika z {Day} do chmury: {Error}; ponowię za {Minutes} min.",
                Day(yesterday), e.Message, settings.LogRetryDelay.TotalMinutes);
        }
    }

    /// <returns>Rozmiar po spakowaniu; null – tego dnia nie ma dziennika.</returns>
    private async Task<int?> UploadLogAsync(DateOnly day, CancellationToken cancellationToken)
    {
        if (logs is null) return null;
        var text = await logs.ReadDayAsync(day, cancellationToken);
        if (text is null) return null;
        if (text.Length > settings.MaxLogCharacters)
            text = "[… początek dziennika obcięty …]\n" + text[^settings.MaxLogCharacters..];
        using var buffer = new MemoryStream();
        await using (var gzip = new GZipStream(buffer, CompressionLevel.SmallestSize))
            await gzip.WriteAsync(Encoding.UTF8.GetBytes(text), cancellationToken);
        return (await api.LogPutAsync(day, buffer.ToArray(), cancellationToken)).SizeBytes;
    }

    private async Task PurgeAsync(AgentConfig agent, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        if (now < nextPurgeAt) return;
        nextPurgeAt = now.AddHours(24);
        await store.PurgeAsync(now.AddDays(-agent.RetentionDays), cancellationToken);
    }

    /// <summary>Wynik polecenia do chmury; nieudane zgłoszenie – ponowienie w następnym cyklu.</summary>
    private async Task ReportAsync(long commandId, JsonObject result, CancellationToken cancellationToken)
    {
        try
        {
            if (!await api.CommandDoneAsync(commandId, result, cancellationToken))
                logger.LogWarning("Chmura nie przyjęła wyniku polecenia {Id} (wygasło albo nie było skierowane do tego agenta).", commandId);
        }
        catch (CloudApiException e) when (e.Kind is CloudErrorKind.Unavailable)
        {
            lock (gate) unreported.Add((commandId, result));
            logger.LogWarning("Nie udało się zgłosić wyniku polecenia {Id}: {Error}; ponowię.", commandId, e.Message);
        }
        catch (CloudApiException e)
        {
            logger.LogWarning("Chmura nie przyjęła wyniku polecenia {Id}: {Error}.", commandId, e.Message);
        }
    }

    private async Task RetryReportsAsync(CancellationToken cancellationToken)
    {
        List<(long Id, JsonObject Result)> pending;
        lock (gate)
        {
            pending = [.. unreported];
            unreported.Clear();
        }
        foreach (var (id, result) in pending) await ReportAsync(id, result, cancellationToken);
    }

    private DateOnly LocalToday(CloudAgentConfig current) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), current.TimeZone).DateTime);

    private static DateOnly? RequestedDay(CloudCommand command) =>
        command.Params?["day"] is JsonValue value && value.TryGetValue<string>(out var text)
        && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

    private static string Day(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static JsonObject Failure(string error) => new() { ["ok"] = false, ["error"] = error };

    private async Task WaitAsync(CancellationToken cancellationToken)
    {
        Task signal;
        lock (gate)
        {
            if (requested.Count > 0) return;
            if (wakeSignal.Task.IsCompleted) wakeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            signal = wakeSignal.Task;
        }
        using var delayCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var delay = Task.Delay(settings.TickInterval, clock, delayCancellation.Token);
        if (await Task.WhenAny(delay, signal) == delay) await delay;
        else await delayCancellation.CancelAsync();
        cancellationToken.ThrowIfCancellationRequested();
    }
}
