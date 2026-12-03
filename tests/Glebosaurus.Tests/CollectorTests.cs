using System.IO.Compression;
using System.Text;
using Glebosaurus.Core.Cloud;
using Glebosaurus.Core.Domain;
using Glebosaurus.Core.Monitoring;
using Glebosaurus.Core.Pairing;
using Glebosaurus.FlowerCare;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Glebosaurus.Tests;

/// <summary>Zbieracz: odczyty tylko z dzierżawą, nasłuch, polecenia i dziennik dnia poprzedniego.</summary>
public sealed class CollectorTests : IDisposable
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeSpan Minute = TimeSpan.FromMinutes(1);

    private readonly TempStore db = new();
    private readonly ManualTimeProvider clock = new(Fixtures.T0);
    private readonly LeaseLedger ledger;
    private readonly SensorLeasePolicy leases;
    private readonly SensorHearingTracker hearing;
    private readonly FakeSensorReader reader = new();
    private readonly FakeListener listener = new();
    private readonly FakeCloudApi api;
    private readonly FakeLogArchive logs = new();
    private readonly CollectorEngine collector;
    private int storedSignals;
    private int leaseChanges;

    public CollectorTests()
    {
        ledger = new(clock);
        leases = new(clock, ledger);
        hearing = new(clock);
        api = new(clock);
        var config = new CloudAgentConfig(Fixtures.Config(Fixtures.Sensor("s1"), Fixtures.Sensor("s2", uuid: "07aaad78f40b0a75")),
            TimeZoneInfo.Utc, 1, new("bestia5", false, null), null, []);
        collector = new(() => config, db.Store, reader, listener, leases, hearing, api, logs, clock, NullLogger.Instance)
        {
            ReadingsStored = () => storedSignals++,
            LeasesChanged = () => leaseChanges++
        };
    }

    public void Dispose() => db.Dispose();

    private void Grant(string sensor, double seconds = 1800, long epoch = 1) =>
        ledger.Apply(ledger.Now(), [new LeaseResult(CloudProtocol.SensorResource(sensor), true) { Epoch = epoch, ValidSeconds = seconds }]);

    private static CloudCommand Command(long id, string kind, string? sensor = null) =>
        new(id, kind, sensor, null, Fixtures.T0, 600);

    [Fact]
    public async Task ReadsOnlySensorsWithLease_AndStoresForUpload()
    {
        Grant("s1");

        await collector.CycleAsync(Ct);

        Assert.Equal([["s1"]], reader.Calls);
        Assert.Equal(1, await db.Store.CountUnsentAsync(Ct));
        Assert.Equal(1, storedSignals);
        var observed = hearing.Observations()["s1"];
        Assert.Equal((0, Fixtures.T0), (observed.ConsecutiveFailures, observed.LastSuccessAt!.Value));
    }

    [Fact]
    public async Task State_ShowsAttemptsResultsAndSignal_ForThePanel()
    {
        Grant("s1");
        Grant("s2");
        reader.Script = sensor => sensor.Id == "s1"
            ? Fixtures.Ok(sensor, 41) with { SignalDbm = -77 }
            : new SensorReadOutcome(sensor, null, SensorReadFailure.NotFound);
        Assert.Null(collector.State.StartedAt);

        await collector.CycleAsync(Ct);

        var state = collector.State;
        Assert.Equal((Fixtures.T0, Fixtures.T0), (state.StartedAt!.Value, state.LastCycleAt!.Value));
        Assert.Empty(state.ReadingNow);
        var s1 = state.Sensors["s1"];
        Assert.Equal((SensorReadFailure.None, 0, -77), (s1.LastResult!.Value, s1.Failures, s1.LastSignalDbm!.Value));
        var s2 = state.Sensors["s2"];
        Assert.Equal((SensorReadFailure.NotFound, 1, Fixtures.T0 + 2 * Minute), (s2.LastResult!.Value, s2.Failures, s2.RetryAt!.Value));
    }

    [Fact]
    public async Task FlowerCare_StoresLightConductivityAndHistory_AndBoundsHistoryByTheLatestKnownReading()
    {
        var fikus = Fixtures.FlowerCare();
        var config = new CloudAgentConfig(Fixtures.Config(fikus), TimeZoneInfo.Utc, 1, new("bestia5", false, null), null, []);
        var engine = new CollectorEngine(() => config, db.Store, reader, listener, leases, hearing, api, logs, clock, NullLogger.Instance);
        // Inny agent czytał czujnik 5 h temu (odczyt w chmurze, lokalnie go nie ma); lokalnie – starszy odczyt.
        api.CloudReadings.Add(Fixtures.Reading("fc", Fixtures.T0.AddHours(-5)));
        await db.Store.AddReadingAsync(Fixtures.Reading("fc", Fixtures.T0.AddDays(-2)), Ct);
        Grant("fc");
        reader.Script = sensor => new SensorReadOutcome(sensor,
            new SensorReading(Fixtures.T0, 41, 21.3m, 99) { LightLux = 1200, ConductivityMicroSiemens = 640 }, SensorReadFailure.None)
        {
            Earlier = [new SensorReading(Fixtures.T0.AddHours(-1), 43, 20.1m, null) { LightLux = 900, ConductivityMicroSiemens = 650 }]
        };

        await engine.CycleAsync(Ct);

        Assert.Equal(Fixtures.T0.AddHours(-5), reader.HistorySince.Single()["fc"]);
        var stored = await db.Store.GetRangeAsync("fc", Fixtures.T0.AddHours(-2), Fixtures.T0, Ct);
        Assert.Equal([(900, 650, (int?)null), (1200, 640, 99)], stored.Select(r => (r.LightLux!.Value, r.ConductivityMicroSiemens!.Value, r.BatteryPercent)));

        // W tej samej epoce dzierżawy chmura nie jest pytana drugi raz – granicą jest już lokalny odczyt.
        var rangeCalls = api.RangeCalls.Count;
        clock.Advance(TimeSpan.FromMinutes(20));
        await engine.HandleCommandAsync(Command(9, "read_now", "fc"), Ct);
        await engine.CycleAsync(Ct);
        Assert.Equal(2, reader.HistorySince.Count);
        Assert.Equal(Fixtures.T0, reader.HistorySince[^1]["fc"]);
        Assert.Equal(rangeCalls, api.RangeCalls.Count);
    }

    [Fact]
    public async Task FlowerCare_LongGap_IsCaughtUpInPortions_WithoutHolesOrDuplicates_ThenTheCurrentState()
    {
        // 2026-12-03: czujnik nieczytany od 8 dób (195 rekordów) – sesja oddaje historię porcjami, zbieracz wraca po 2 min.
        var fikus = Fixtures.FlowerCare();
        var config = new CloudAgentConfig(Fixtures.Config(fikus), TimeZoneInfo.Utc, 1, new("bestia5", false, null), null, []);
        var engine = new CollectorEngine(() => config, db.Store, reader, listener, leases, hearing, api, logs, clock, NullLogger.Instance);
        const uint deviceTime = 195 * 3600 + 1500;
        var records = Enumerable.Range(0, 195).Select(i => (3600 + (uint)i * 3600, new FlowerCareValues(200, 100 * i, 30 + i % 50, 500))).ToList();
        var sensorStart = Fixtures.T0.AddSeconds(-deviceTime);
        await db.Store.AddReadingAsync(Fixtures.Reading("fc", sensorStart.AddSeconds(records[9].Item1)), Ct);   // ostatni odczyt przed luką
        var device = new FakeFlowerCare(records, deviceTime, newestFirst: false) { Clock = clock, PerOperation = TimeSpan.FromMilliseconds(45) };
        reader.Script = sensor =>
        {
            DateTimeOffset? since = reader.HistorySince[^1].TryGetValue(sensor.Id, out var known) ? known : null;
            var connectedAt = clock.GetUtcNow();
            var result = new FlowerCareSession(device, clock).ReadAsync(since, FlowerCareOutcome.HistoryOptions, Ct).GetAwaiter().GetResult();
            return FlowerCareOutcome.From(sensor, result, since, connectedAt, -70);
        };

        for (var cycle = 0; cycle < 10; cycle++)
        {
            Grant("fc");
            await engine.CycleAsync(Ct);
            if (engine.State.Sensors["fc"].LastResult == SensorReadFailure.None) break;
            clock.Advance(TimeSpan.FromMinutes(2) + TimeSpan.FromSeconds(1));
        }

        Assert.InRange(reader.Calls.Count, 3, 6);
        var stored = await db.Store.GetRangeAsync("fc", sensorStart, clock.GetUtcNow(), Ct);
        Assert.Equal(80, stored[0].BatteryPercent);                                     // odczyt sprzed luki
        Assert.Equal(Enumerable.Range(10, 185).Select(i => 100 * i), stored.Skip(1).SkipLast(1).Select(r => r.LightLux!.Value));
        Assert.Equal((100, 187), (stored[^1].BatteryPercent!.Value, stored.Count));     // stan bieżący – dopiero z ostatnią porcją
        Assert.Equal(0, hearing.Observations()["fc"].ConsecutiveFailures);
    }

    [Fact]
    public async Task TuyaSensorsGetNoHistoryBound()
    {
        Grant("s1");
        await db.Store.AddReadingAsync(Fixtures.Reading("s1", Fixtures.T0.AddDays(-1)), Ct);

        await collector.CycleAsync(Ct);

        Assert.Empty(reader.HistorySince.Single());
    }

    [Fact]
    public async Task WithoutLease_NothingIsRead()
    {
        await collector.CycleAsync(Ct);
        Assert.Empty(reader.Calls);
    }

    [Fact]
    public async Task ReadInterval_IsRespected()
    {
        Grant("s1");
        await collector.CycleAsync(Ct);
        clock.Advance(10 * Minute);
        Grant("s1");
        await collector.CycleAsync(Ct);
        clock.Advance(5 * Minute);
        Grant("s1");
        await collector.CycleAsync(Ct);

        Assert.Equal(2, reader.Calls.Count);
    }

    [Fact]
    public async Task LeaseMustCoverListeningAndQueue()
    {
        Grant("s1", seconds: 179);   // 2 min odczytu + 60 s nasłuchu = 180 s
        await collector.CycleAsync(Ct);
        Assert.Empty(reader.Calls);

        Grant("s1", seconds: 190);
        Grant("s2", seconds: 190);   // drugi w kolejce potrzebuje jeszcze 20 s
        await collector.CycleAsync(Ct);
        Assert.Equal([["s1"]], reader.Calls);
    }

    [Fact]
    public async Task ListensToAllSensorsEveryFourMinutes()
    {
        listener.Script = sensors => [new("s2", -71, 4)];

        await collector.CycleAsync(Ct);
        clock.Advance(3 * Minute);
        await collector.CycleAsync(Ct);
        clock.Advance(Minute);
        listener.Script = sensors => [new("s2", -75, 3)];
        await collector.CycleAsync(Ct);

        Assert.Equal([["s1", "s2"], ["s1", "s2"]], listener.Calls);
        var s2 = hearing.Observations()["s2"];
        Assert.Equal(-73, s2.Rssi);   // średnia wykładnicza (-71, -75)
        Assert.Equal(Fixtures.T0 + 4 * Minute, s2.LastHeardAt);
        Assert.False(hearing.Observations().ContainsKey("s1"));
    }

    [Fact]
    public async Task HearingSummary_OncePerHour_CountsHeardSensorsAndPackets()
    {
        var log = new CapturingLogger();
        var config = new CloudAgentConfig(Fixtures.Config(Fixtures.Sensor("s1"), Fixtures.Sensor("s2", uuid: "07aaad78f40b0a75")),
            TimeZoneInfo.Utc, 1, new("mi11", false, null), null, []);
        var engine = new CollectorEngine(() => config, db.Store, reader, listener, leases, hearing, api, logs, clock, log);
        var round = 0;
        listener.Script = _ => round++ % 2 == 0 ? [new("s1", -70, 6), new("s2", -80, 2)] : [new("s2", -80, 4)];

        for (var minute = 0; minute < 60; minute += 4)
        {
            await engine.CycleAsync(Ct);
            clock.Advance(4 * Minute);
        }
        Assert.DoesNotContain(log.Entries, e => e.Message.StartsWith("Nasłuch za", StringComparison.Ordinal));
        await engine.CycleAsync(Ct);                    // 16. nasłuch, godzina od pierwszego

        var summary = Assert.Single(log.Entries, e => e.Message.StartsWith("Nasłuch za", StringComparison.Ordinal));
        Assert.Equal(LogLevel.Information, summary.Level);
        Assert.Equal("Nasłuch za ostatnie 60 min: nasłuchów 16 (po 30 s), słyszanych czujników średnio 1,5 z 2 (najmniej 1), " +
            "pakietów na słyszany czujnik średnio 4,0.", summary.Message);
    }

    [Fact]
    public async Task Failures_BackOff_AndAfterThreeTheSensorIsHandedOver()
    {
        Grant("s1");
        reader.Script = sensor => new(sensor, null, SensorReadFailure.NotFound);

        await collector.CycleAsync(Ct);
        await collector.CycleAsync(Ct);                 // wstrzymanie 2 min
        clock.Advance(2 * Minute);
        await collector.CycleAsync(Ct);
        clock.Advance(4 * Minute);
        await collector.CycleAsync(Ct);                 // drugie wstrzymanie – 5 min
        Assert.Equal(2, reader.Calls.Count);
        clock.Advance(Minute);
        await collector.CycleAsync(Ct);

        Assert.Equal(3, reader.Calls.Count);
        Assert.Equal(Fixtures.T0 + 17 * Minute, collector.State.Sensors["s1"].RetryAt);   // trzecie – 10 min
        Assert.Equal(3, hearing.Observations()["s1"].ConsecutiveFailures);
        var plan = leases.Plan(["s1", "s2"], hearing.Observations().ToDictionary(o => o.Key, o => o.Value.ToHearing()));
        Assert.Equal("sensor:s1", Assert.Single(plan.Releases).Resource);
    }

    [Fact]
    public async Task Retries_NeverWaitLongerThanTheReadInterval()
    {
        var sensor = Fixtures.Sensor("s1");
        sensor.ReadIntervalMinutes = 3;
        var config = new CloudAgentConfig(Fixtures.Config(sensor), TimeZoneInfo.Utc, 1, new("bestia5", false, null), null, []);
        var engine = new CollectorEngine(() => config, db.Store, reader, listener, leases, hearing, api, logs, clock, NullLogger.Instance);
        Grant("s1");
        reader.Script = s => new(s, null, SensorReadFailure.Error, "rozłączono");

        await engine.CycleAsync(Ct);
        clock.Advance(2 * Minute);
        await engine.CycleAsync(Ct);                    // druga porażka: 5 min > odstęp 3 min

        Assert.Equal(Fixtures.T0 + 5 * Minute, engine.State.Sensors["s1"].RetryAt);
    }

    [Fact]
    public async Task SessionCutInHistory_StoresHistoryWithSensorTimes_KeepsLease_AndRetriesAfterTwoMinutes()
    {
        // Alpinarium 2026-11-18: przerwana sesja oddała najstarszą część historii; agent wpisał jej ostatni rekord jako „teraz”.
        Grant("s1");
        var threeDaysAgo = Fixtures.T0 - TimeSpan.FromDays(3);
        reader.Script = sensor => new(sensor, null, SensorReadFailure.Incomplete, "sesja urwana w trakcie historii czujnika")
            { Earlier = [Fixtures.Soil(threeDaysAgo, 94), Fixtures.Soil(threeDaysAgo + TimeSpan.FromHours(1), 93)] };

        await collector.CycleAsync(Ct);
        clock.Advance(Minute);
        await collector.CycleAsync(Ct);                 // przed upływem 2 min – bez ponownego połączenia (czujnik odpoczywa)

        var stored = await db.Store.GetRecentAsync("s1", 10, Ct);
        Assert.Equal([threeDaysAgo + TimeSpan.FromHours(1), threeDaysAgo], stored.Select(r => r.At));
        Assert.Equal(2, await db.Store.CountUnsentAsync(Ct));
        Assert.Equal(1, storedSignals);
        Assert.Equal(0, hearing.Observations()["s1"].ConsecutiveFailures); // połączenie działało – czujnik zostaje u tego agenta
        Assert.Single(reader.Calls);

        reader.Script = sensor => Fixtures.Ok(sensor, 96);
        clock.Advance(Minute);
        await collector.CycleAsync(Ct);
        Assert.Equal(2, reader.Calls.Count);
        Assert.Equal(96, (await db.Store.GetLatestAsync("s1", Ct))!.MoisturePercent);
    }

    [Fact]
    public async Task TakenOverSensor_ReadRecentlyByPreviousOwner_WaitsForTheInterval()
    {
        // Poprzedni właściciel czytał 5 min temu, a jego odczyt nie dotarł jeszcze przez kopię odczytów.
        api.CloudReadings.Add(Fixtures.Reading("s1", Fixtures.T0 - 5 * Minute));
        Grant("s1", epoch: 7);

        await collector.CycleAsync(Ct);
        clock.Advance(Minute);
        Grant("s1", epoch: 7);
        await collector.CycleAsync(Ct);

        Assert.Empty(reader.Calls);
        Assert.Equal([["s1"]], api.RangeCalls);           // raz na epokę – nie co obrót pętli

        clock.Advance(9 * Minute);                        // odstęp (15 min) od odczytu poprzedniego właściciela
        Grant("s1", epoch: 7);
        await collector.CycleAsync(Ct);
        Assert.Equal([["s1"]], reader.Calls);
        Assert.Single(api.RangeCalls);
    }

    [Fact]
    public async Task TakenOverSensor_WithoutARecentReadingInTheCloud_IsReadAtOnce()
    {
        api.CloudReadings.Add(Fixtures.Reading("s1", Fixtures.T0 - TimeSpan.FromHours(2)));
        Grant("s1", epoch: 3);
        await collector.CycleAsync(Ct);
        Assert.Single(reader.Calls);

        // Kolejna epoka (czujnik oddany i odzyskany) – własny odczyt jest świeży, więc chmura nie jest nawet pytana.
        clock.Advance(Minute);
        Grant("s1", epoch: 5);
        await collector.CycleAsync(Ct);
        Assert.Single(reader.Calls);
        Assert.Single(api.RangeCalls);
    }

    [Fact]
    public async Task TakeoverCheck_WithoutNetwork_ReadsByTheLocalDatabase()
    {
        api.RangeFailures.Enqueue(new(CloudErrorKind.Unavailable, "brak sieci"));
        Grant("s1");

        await collector.CycleAsync(Ct);

        Assert.Equal([["s1"]], reader.Calls);
    }

    [Fact]
    public async Task ReadNow_DoesNotAskTheCloudForTheLatestReading()
    {
        api.CloudReadings.Add(Fixtures.Reading("s1", Fixtures.T0 - Minute));
        Grant("s1");

        await collector.HandleCommandAsync(Command(9, "read_now", "s1"), Ct);
        await collector.CycleAsync(Ct);

        Assert.Equal([["s1"]], reader.Calls);
        Assert.Empty(api.RangeCalls);
    }

    [Fact]
    public async Task ReadNow_SkipsInterval_AndReportsResult()
    {
        Grant("s1");
        await collector.CycleAsync(Ct);
        clock.Advance(Minute);

        Assert.True(await collector.HandleCommandAsync(Command(7, "read_now", "s1"), Ct));
        await collector.CycleAsync(Ct);

        Assert.Equal(2, reader.Calls.Count);
        var (id, result) = Assert.Single(api.Done);
        Assert.Equal(7, id);
        Assert.True((bool)result!["ok"]!);
        Assert.Equal(50, (int)result["moisture"]!);
    }

    [Fact]
    public async Task ReadNow_WithoutLeaseOrForUnknownSensor_ReportsFailure()
    {
        await collector.HandleCommandAsync(Command(1, "read_now", "s1"), Ct);
        await collector.HandleCommandAsync(Command(2, "read_now", "nieznany"), Ct);
        await collector.CycleAsync(Ct);

        Assert.Empty(reader.Calls);
        Assert.Equal([1L, 2L], api.Done.Select(d => d.Id).Order());
        Assert.All(api.Done, d => Assert.False((bool)d.Result!["ok"]!));
    }

    [Fact]
    public async Task Release_HandsSensorOverImmediately()
    {
        Grant("s1");

        Assert.True(await collector.HandleCommandAsync(Command(3, "release", "s1"), Ct));

        Assert.False(leases.CanRead("s1"));
        Assert.Equal(1, leaseChanges);
        Assert.Equal(3, Assert.Single(api.Done).Id);
        Assert.Equal("sensor:s1", Assert.Single(leases.Plan(["s1"], new Dictionary<string, SensorHearing>()).Releases).Resource);
        await collector.CycleAsync(Ct);
        Assert.Empty(reader.Calls);
    }

    [Fact]
    public async Task SendLog_UploadsGzippedLog()
    {
        var today = DateOnly.FromDateTime(Fixtures.T0.UtcDateTime);
        logs.Days[today] = "06:00:00 info: zażółć gęślą jaźń\n";

        Assert.True(await collector.HandleCommandAsync(Command(4, "send_log"), Ct));

        var (day, gzip) = Assert.Single(api.Logs);
        Assert.Equal(today, day);
        using var stream = new GZipStream(new MemoryStream(gzip), CompressionMode.Decompress);
        Assert.Equal(logs.Days[today], new StreamReader(stream, Encoding.UTF8).ReadToEnd());
        Assert.True((bool)Assert.Single(api.Done).Result!["ok"]!);
    }

    [Fact]
    public async Task YesterdaysLog_IsUploadedOncePerDay_AndRetriedAfterFailure()
    {
        var today = DateOnly.FromDateTime(Fixtures.T0.UtcDateTime);
        logs.Days[today.AddDays(-1)] = "wczoraj\n";
        api.LogFailures.Enqueue(new(CloudErrorKind.Unavailable, "brak sieci"));

        await collector.CycleAsync(Ct);                 // porażka
        clock.Advance(Minute);
        await collector.CycleAsync(Ct);                 // jeszcze czeka
        clock.Advance(4 * Minute);
        await collector.CycleAsync(Ct);                 // ponowienie po 5 min
        clock.Advance(Minute);
        await collector.CycleAsync(Ct);                 // już wysłany

        Assert.Equal(today.AddDays(-1), Assert.Single(api.Logs).Day);

        clock.Advance(TimeSpan.FromDays(1));            // następny dzień: dziennika nie ma – nic nie wysyła i nie pyta co cykl
        await collector.CycleAsync(Ct);
        await collector.CycleAsync(Ct);
        Assert.Single(api.Logs);
        Assert.Equal(1, logs.Reads.Count(d => d == today));
    }

    // ---- Agent bez Bluetooth ("bluetooth": false – np. Raspberry Pi jako sam nadawca) ---------------------------------

    private CollectorEngine WithoutRadio()
    {
        var config = new CloudAgentConfig(Fixtures.Config(Fixtures.Sensor("s1")), TimeZoneInfo.Utc, 1, new("malina", true, 1), null, []);
        return new(() => config, db.Store, null, null, leases, hearing, api, logs, clock, NullLogger.Instance);
    }

    [Fact]
    public async Task WithoutRadio_NeverListensOrReads_EvenWithLease()
    {
        var collector = WithoutRadio();
        Grant("s1");   // np. dzierżawa sprzed zmiany konfiguracji – i tak nie ma czym czytać

        await collector.CycleAsync(Ct);
        clock.Advance(10 * Minute);
        await collector.CycleAsync(Ct);

        Assert.False(collector.HasRadio);
        Assert.Empty(hearing.Observations());
        Assert.Equal(0, await db.Store.CountUnsentAsync(Ct));
        Assert.Equal(Fixtures.T0 + 10 * Minute, collector.State.LastCycleAt);
        Assert.Null(collector.State.LastCycleError);
    }

    [Fact]
    public async Task WithoutRadio_ReadNowFails_ButLogsReleaseAndCleanupWork()
    {
        var collector = WithoutRadio();
        var today = DateOnly.FromDateTime(Fixtures.T0.UtcDateTime);
        logs.Days[today.AddDays(-1)] = "wczoraj\n";
        logs.Days[today] = "dziś\n";

        Assert.True(await collector.HandleCommandAsync(Command(1, "read_now", "s1"), Ct));
        Assert.True(await collector.HandleCommandAsync(Command(2, "send_log"), Ct));
        Assert.True(await collector.HandleCommandAsync(Command(3, "release", "s1"), Ct));
        await collector.CycleAsync(Ct);

        var readNow = Assert.Single(api.Done, d => d.Id == 1);
        Assert.False((bool)readNow.Result!["ok"]!);
        Assert.Equal(CollectorEngine.NoRadioError, (string)readNow.Result["error"]!);
        Assert.True((bool)Assert.Single(api.Done, d => d.Id == 2).Result!["ok"]!);
        Assert.Contains(api.Done, d => d.Id == 3);
        Assert.Equal([today, today.AddDays(-1)], api.Logs.Select(l => l.Day));   // send_log i wczorajszy dziennik w cyklu
    }

    [Fact]
    public void RadioIsAllOrNothing() =>
        Assert.Throws<ArgumentException>(() => new CollectorEngine(() => null, db.Store, reader, null, leases, hearing, api, logs, clock,
            NullLogger.Instance));

    [Fact]
    public async Task OtherCommands_AreNotForCollector()
    {
        Assert.False(await collector.HandleCommandAsync(Command(5, "report_now"), Ct));
        Assert.False(await collector.HandleCommandAsync(Command(7, "mail_test"), Ct));
        Assert.Empty(api.Done);
    }

    /// <summary>Parowanie zdalne trzyma radio: obrót zbieracza bez nasłuchu i odczytów, zlecony odczyt czeka na następny.</summary>
    [Fact]
    public async Task WhilePairingHoldsTheRadio_NoListeningOrReading_RequestsWait()
    {
        var radio = new RadioGate();
        var config = new CloudAgentConfig(Fixtures.Config(Fixtures.Sensor("s1")), TimeZoneInfo.Utc, 1, new("bestia5", false, null), null, []);
        var engine = new CollectorEngine(() => config, db.Store, reader, listener, leases, hearing, api, logs, clock, NullLogger.Instance, radio: radio);
        Grant("s1");
        await radio.EnterAsync(Ct);
        Assert.True(await engine.HandleCommandAsync(Command(9, "read_now", "s1"), Ct));

        await engine.CycleAsync(Ct);
        Assert.Empty(reader.Calls);
        Assert.Empty(listener.Calls);
        Assert.Empty(api.Done);

        radio.Exit();
        await engine.CycleAsync(Ct);
        Assert.Equal([["s1"]], reader.Calls);
        Assert.False(radio.Busy);
    }

    /// <summary>Agent bez parowania zdalnego (Android, Linux na razie) odpowiada od razu – strona nie czeka 15 min.</summary>
    [Fact]
    public async Task Pair_WithoutRemotePairing_IsRefusedWithReason()
    {
        Assert.True(await collector.HandleCommandAsync(Command(6, "pair", "s1"), Ct));

        var (id, result) = Assert.Single(api.Done);
        Assert.Equal(6, id);
        Assert.Equal(CollectorEngine.NoPairingError, (string)result!["error"]!);
    }

    [Fact]
    public async Task ResultThatCouldNotBeReported_IsRetried()
    {
        Grant("s1");
        api.DoneFailures.Enqueue(new(CloudErrorKind.Unavailable, "brak sieci"));

        await collector.HandleCommandAsync(Command(8, "release", "s1"), Ct);
        Assert.Empty(api.Done);
        await collector.CycleAsync(Ct);

        Assert.Equal(8, Assert.Single(api.Done).Id);
    }
}
