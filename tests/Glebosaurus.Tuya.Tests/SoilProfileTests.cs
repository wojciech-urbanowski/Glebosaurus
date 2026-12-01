namespace Glebosaurus.Tuya.Tests;

public class SoilProfileTests
{
    private static TuyaDataPoint Value(int id, int value) =>
        new(id, 2, value.ToString("X8"), value.ToString(), null);

    private static TuyaDataPoint Enum(int id, int value) =>
        new(id, 4, value.ToString("X2"), value.ToString(), null);

    [Fact]
    public void Sgs01MapsValuesObservedOnRealSensor()
    {
        // Odczyt z ATLO SMS1 (gvygg3m8) 2026-11-13, czujnik w powietrzu.
        var points = new[] { Value(6, 0), Value(3, 18), Value(5, 237), Value(15, 33), Enum(14, 1), Enum(9, 0) };
        var at = DateTimeOffset.Parse("2026-11-13T11:59:00+01:00");

        var reading = SoilSensorProfiles.Map(SoilSensorProfiles.Sgs01, points, at);

        Assert.Equal(at, reading.At);
        Assert.Equal(18, reading.MoisturePercent);
        Assert.Equal(23.7m, reading.SoilTemperatureCelsius);
        Assert.Equal(33, reading.BatteryPercent);
        Assert.Equal(1, reading.BatteryState);
        Assert.Equal("0", reading.RawDataPoints[9]);
    }

    [Theory]
    [InlineData("0000FFFB", -5)]     // mi11 2026-11-30: czujnik przy mrozie, dotąd 6553,1 °C
    [InlineData("0000FFFF", -1)]     // dotąd 6553,5 °C
    [InlineData("0000FF97", -105)]
    [InlineData("FFFFFFFB", -5)]     // gdyby firmware rozszerzał znak jak należy
    [InlineData("000000ED", 237)]
    [InlineData("00000000", 0)]
    public void Sgs01TemperatureIsSignedSixteenBitValueInFourByteField(string hex, int tenths)
    {
        var points = TuyaProtocol.ParseDataPoints(Convert.FromHexString("050204" + hex));

        var reading = SoilSensorProfiles.Map(SoilSensorProfiles.Sgs01, points, DateTimeOffset.UnixEpoch);

        Assert.Equal(tenths / 10m, reading.SoilTemperatureCelsius);
    }

    [Fact]
    public void FrostReachesHistoryRecordsToo()
    {
        var at = DateTimeOffset.Parse("2026-11-30T03:00:00+01:00");
        var points = new[] { Timed(3, 56, at), Timed(5, 65521, at), Timed(15, 56, at), Value(3, 55), Value(5, 65531), Value(15, 56) };

        var session = SoilSensorProfiles.MapSession(SoilSensorProfiles.Sgs01, points, at.AddHours(1), truncated: false);

        Assert.Equal(-1.5m, Assert.Single(session.Earlier).SoilTemperatureCelsius);
        Assert.Equal(-0.5m, session.Current!.SoilTemperatureCelsius);
    }

    [Fact]
    public void LaterReportOfTheSameDatapointWins()
    {
        var reading = SoilSensorProfiles.Map(SoilSensorProfiles.Sgs01, [Value(3, 20), Value(3, 18)], DateTimeOffset.UnixEpoch);
        Assert.Equal(18, reading.MoisturePercent);
    }

    private static TuyaDataPoint Timed(int id, int value, DateTimeOffset at) =>
        new(id, 2, value.ToString("X8"), value.ToString(), at);

    /// <summary>Jeden rekord historii: wilgotność, temperatura ×10 i bateria z tym samym czasem czujnika.</summary>
    private static TuyaDataPoint[] Record(string time, int moisture, int tenths, int battery)
    {
        var at = DateTimeOffset.Parse($"2026-11-13T{time}+01:00");
        return [Timed(3, moisture, at), Timed(5, tenths, at), Timed(15, battery, at)];
    }

    [Fact]
    public void MapAllBuildsOneRecordPerSensorTimeInArrivalOrderAndGivesUntimedPointsTheConnectionTime()
    {
        // Przebieg zaobserwowany 2026-11-13: historia przychodzi w ramkach 0x8003 od najstarszego, stan z chwili połączenia jest ostatni.
        var t1 = DateTimeOffset.Parse("2026-11-13T14:13:47+01:00");
        var t2 = DateTimeOffset.Parse("2026-11-13T15:13:47+01:00");
        var connected = DateTimeOffset.Parse("2026-11-13T15:30:00+01:00");
        var points = new[]
        {
            Timed(3, 79, t1), Timed(5, 160, t1), Timed(15, 30, t1),
            Timed(3, 81, t2), Timed(5, 99, t2), Timed(15, 30, t2),
            Value(3, 80), Value(5, 120)                              // zwykły raport stanu, bez czasu czujnika
        };

        var readings = SoilSensorProfiles.MapAll(SoilSensorProfiles.Sgs01, points, connected);

        Assert.Equal([t1, t2, connected], readings.Select(r => r.At));
        Assert.Equal([79, 81, 80], readings.Select(r => r.MoisturePercent));
        Assert.Equal([16.0m, 9.9m, 12.0m], readings.Select(r => r.SoilTemperatureCelsius));
    }

    [Fact]
    public void MapAllKeepsEveryRecordEvenWhenSensorRepeatsTheSameDatapoint()
    {
        // Regresja: sesja scalała punkty o tym samym numerze, więc z całej historii zostawał jeden rekord.
        var start = DateTimeOffset.Parse("2026-11-13T10:00:00+01:00");
        var points = Enumerable.Range(0, 5).SelectMany(i => new[] { Timed(3, 20 + i, start.AddHours(i)), Timed(5, 200, start.AddHours(i)) });

        var readings = SoilSensorProfiles.MapAll(SoilSensorProfiles.Sgs01, points, start.AddHours(4).AddMinutes(1));

        Assert.Equal([20, 21, 22, 23, 24], readings.Select(r => r.MoisturePercent));
        Assert.Equal(Enumerable.Range(0, 5).Select(i => start.AddHours(i)), readings.Select(r => r.At)); // zegar dobry – bez przesunięcia
    }

    [Fact]
    public void MapAllRebasesRecordsAfterSensorClockResetSoTheLastOneIsTheConnectionState()
    {
        // Cisy 2026-11-13 po wymianie baterii (listen o 15:48:50): dwa ostatnie rekordy liczą czas od restartu i są o ok. 24 min
        // wstecz; 15:14:52 (w ziemi, 61%) jest sprzed wymiany i jest prawdziwy. Czujnik wysłał je w tej kolejności.
        var connected = DateTimeOffset.Parse("2026-11-13T15:48:50+01:00");
        var points = new[]
        {
            Record("13:54:55", 15, 177, 21), Record("14:16:55", 15, 177, 21), Record("15:14:52", 61, 102, 21),
            Record("15:14:06", 16, 160, 56), Record("15:24:42", 16, 160, 56)
        }.SelectMany(record => record);

        var readings = SoilSensorProfiles.MapAll(SoilSensorProfiles.Sgs01, points, connected);

        Assert.Equal([15, 15, 61, 16, 16], readings.Select(r => r.MoisturePercent));
        Assert.Equal(
            [DateTimeOffset.Parse("2026-11-13T13:54:55+01:00"), DateTimeOffset.Parse("2026-11-13T14:16:55+01:00"),
             DateTimeOffset.Parse("2026-11-13T15:14:52+01:00"), // sprzed restartu – bez zmian
             DateTimeOffset.Parse("2026-11-13T15:38:14+01:00"), // restart: 10 min 36 s przed połączeniem
             connected],                                        // rekord z chwili połączenia
            readings.Select(r => r.At));
        Assert.Equal(56, readings[^1].BatteryPercent); // „stan teraz” to ostatni rekord (nowe baterie, w powietrzu), nie 61% z gleby
    }

    [Fact]
    public void MapAllRebasesWholeSeriesWhenClockIsOffButNeverWentBackwards()
    {
        var connected = DateTimeOffset.Parse("2026-11-13T12:00:00+01:00");
        var points = new[] { Record("10:00:00", 40, 200, 80), Record("10:10:00", 41, 200, 80) }.SelectMany(record => record);

        var readings = SoilSensorProfiles.MapAll(SoilSensorProfiles.Sgs01, points, connected);

        Assert.Equal([connected - TimeSpan.FromMinutes(10), connected], readings.Select(r => r.At));
    }

    [Fact]
    public void MapAllLeavesAnAccurateClockAlone()
    {
        // Cyprysek: rekord z połączenia miał czas o kilkanaście sekund wcześniejszy niż moment odbioru.
        var connected = DateTimeOffset.Parse("2026-11-13T15:30:12+01:00");
        var points = new[] { Record("14:13:47", 79, 160, 30), Record("15:29:59", 81, 99, 30) }.SelectMany(record => record);

        var readings = SoilSensorProfiles.MapAll(SoilSensorProfiles.Sgs01, points, connected);

        Assert.Equal([DateTimeOffset.Parse("2026-11-13T14:13:47+01:00"), DateTimeOffset.Parse("2026-11-13T15:29:59+01:00")],
            readings.Select(r => r.At));
    }

    [Fact]
    public void TruncatedSessionWithoutLiveReportKeepsSensorTimesAndHasNoCurrentState()
    {
        // Alpinarium 2026-11-18: limit 180 s urwał sesję w trakcie historii (czujnik oddaje ją od najstarszego, raport stanu na
        // końcu). Ostatni odebrany rekord był sprzed ok. 3 dni – zakotwiczenie go na chwili połączenia przesunęło całą paczkę.
        var connected = DateTimeOffset.Parse("2026-11-18T19:11:21+01:00");
        var points = new[] { Record("12:11:55", 94, 71, 24), Record("13:13:35", 94, 74, 24) }.SelectMany(record => record);

        var session = SoilSensorProfiles.MapSession(SoilSensorProfiles.Sgs01, points, connected, truncated: true);

        Assert.Null(session.Current);
        Assert.Equal([DateTimeOffset.Parse("2026-11-13T12:11:55+01:00"), DateTimeOffset.Parse("2026-11-13T13:13:35+01:00")],
            session.Earlier.Select(r => r.At)); // czasy czujnika, bez przesunięcia
    }

    [Fact]
    public void TruncatedSessionDropsRecordsFromTheFutureInsteadOfGuessingTheirTime()
    {
        var connected = DateTimeOffset.Parse("2026-11-13T12:00:00+01:00");
        var points = new[] { Record("11:00:00", 40, 200, 80), Record("13:00:00", 41, 200, 80) }.SelectMany(record => record);

        var session = SoilSensorProfiles.MapSession(SoilSensorProfiles.Sgs01, points, connected, truncated: true);

        Assert.Equal([40], session.Earlier.Select(r => r.MoisturePercent));
        Assert.Null(session.Current);
    }

    [Fact]
    public void TruncatedSessionThatGotTheLiveReportStillHasTheCurrentState()
    {
        // Laurowiśnia szafka 2026-11-18: historia i raport stanu doszły, limit złapał dopiero oczekiwanie na ciszę.
        var connected = DateTimeOffset.Parse("2026-11-13T19:19:58+01:00");
        var points = Record("18:59:20", 49, 120, 14).Concat([Value(3, 49), Value(5, 120)]);

        var session = SoilSensorProfiles.MapSession(SoilSensorProfiles.Sgs01, points, connected, truncated: true);

        Assert.Equal(connected, session.Current!.At);
        Assert.Equal([DateTimeOffset.Parse("2026-11-13T18:59:20+01:00")], session.Earlier.Select(r => r.At));
    }

    [Fact]
    public void CompleteSessionIsMapAllSplitIntoCurrentStateAndHistory()
    {
        // Ten sam przypadek co restart zegara (Cisy): bez przerwania sesji zostaje dotychczasowe kotwiczenie.
        var connected = DateTimeOffset.Parse("2026-11-13T12:00:00+01:00");
        var points = new[] { Record("10:00:00", 40, 200, 80), Record("10:10:00", 41, 200, 80) }.SelectMany(record => record).ToArray();

        var session = SoilSensorProfiles.MapSession(SoilSensorProfiles.Sgs01, points, connected, truncated: false);

        var all = SoilSensorProfiles.MapAll(SoilSensorProfiles.Sgs01, points, connected);
        Assert.Equal((connected, 41), (session.Current!.At, session.Current.MoisturePercent));
        Assert.Equal(all.Take(1).Select(r => (r.At, r.MoisturePercent)), session.Earlier.Select(r => (r.At, r.MoisturePercent)));
        Assert.Equal(connected - TimeSpan.FromMinutes(10), session.Earlier[0].At); // dotychczasowe kotwiczenie zostaje
    }

    [Fact]
    public void MapAllSkipsRecordsThatCarryNoSoilMeasurement()
    {
        // Rekord z 13:13:23 miał tylko DP15 (bateria) i DP14 – to nie jest pomiar gleby.
        var at = DateTimeOffset.Parse("2026-11-13T13:13:23+01:00");
        var points = new[] { Timed(15, 30, at), new TuyaDataPoint(14, 4, "01", "1", at) };

        Assert.Empty(SoilSensorProfiles.MapAll(SoilSensorProfiles.Sgs01, points, at.AddHours(2)));
    }

    [Fact]
    public void MissingDatapointsStayNullInsteadOfBecomingZero()
    {
        var reading = SoilSensorProfiles.Map(SoilSensorProfiles.Sgs01, [Value(3, 18)], DateTimeOffset.UnixEpoch);
        Assert.Null(reading.SoilTemperatureCelsius);
        Assert.Null(reading.BatteryPercent);
    }

    [Theory]
    [InlineData("gvygg3m8", SoilSensorProfiles.Sgs01)]
    [InlineData("jabotj1z", SoilSensorProfiles.Sgs01)]
    [InlineData("ojzlzzsw", SoilSensorProfiles.Ojzlzzsw)]
    public void KnownProductsSelectTheirProfile(string productId, string expected) =>
        Assert.Equal(expected, SoilSensorProfiles.ForProduct(productId));

    [Fact]
    public void UnknownProductHasNoProfile() => Assert.Null(SoilSensorProfiles.ForProduct("zzzzzzzz"));

    [Theory]
    [InlineData(0, "niski")]    // w bazie tylko przy DP15 16–19%
    [InlineData(1, "średni")]   // w bazie przy DP15 21–56%
    [InlineData(2, "wysoki")]
    [InlineData(3, null)]
    [InlineData(-1, null)]
    [InlineData(null, null)]
    public void Dp14IsBatteryStateLowMiddleHigh(int? state, string? expected) =>
        Assert.Equal(expected, SoilSensorProfiles.BatteryStateName(state));
}
