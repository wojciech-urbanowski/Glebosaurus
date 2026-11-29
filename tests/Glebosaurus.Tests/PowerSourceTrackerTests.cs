using Glebosaurus.Core.Cloud;

namespace Glebosaurus.Tests;

/// <summary>Od kiedy telefon jest na baterii albo na ładowarce – zmiany widziane na bieżąco, po restarcie i po przerwie.</summary>
public sealed class PowerSourceTrackerTests : IDisposable
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 29, 8, 0, 0, TimeSpan.Zero);
    private static readonly TimeSpan Sync = TimeSpan.FromSeconds(90);
    private readonly ManualTimeProvider clock = new(T0);
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("glebosaurus-power-");

    public void Dispose() => directory.Delete(recursive: true);

    private string FilePath => Path.Combine(directory.FullName, "power-source.json");

    private PowerSourceTracker NewProcess() => new(new PowerSourceFile(FilePath), clock);

    [Fact]
    public void Unknown_UntilAChangeIsSeen_ThenCountsFromIt()
    {
        var tracker = NewProcess();

        Assert.Null(tracker.Observe(plugged: true, 80));       // od kiedy na ładowarce – nie wiadomo
        clock.Advance(Sync);
        Assert.Null(tracker.Observe(plugged: true, 81));
        clock.Advance(Sync);
        Assert.Equal(TimeSpan.Zero, tracker.Observe(plugged: false, 81));   // odłączona między odczytami
        clock.Advance(TimeSpan.FromHours(30));
        // 30 h bez odczytu to przerwa, ale stan ten sam i poziom spadł – początek zostaje.
        Assert.Equal(TimeSpan.FromHours(30), tracker.Observe(plugged: false, 40));
    }

    [Fact]
    public void OnBattery_CountsUpWithEachSync_AndChargerResetsIt()
    {
        var tracker = NewProcess();
        tracker.Observe(plugged: true, 95);
        clock.Advance(Sync);
        tracker.Observe(plugged: false, 95);

        for (var i = 0; i < 40; i++)
        {
            clock.Advance(Sync);
            Assert.Equal(Sync * (i + 1), tracker.Observe(plugged: false, 95 - i / 10));
        }
        clock.Advance(Sync);
        Assert.Equal(TimeSpan.Zero, tracker.Observe(plugged: true, 91));
        clock.Advance(Sync);
        Assert.Equal(Sync, tracker.Observe(plugged: true, 92));
    }

    [Fact]
    public void SurvivesRestart_WhenNothingChangedMeanwhile()
    {
        var first = NewProcess();
        first.Observe(plugged: true, 100);
        clock.Advance(Sync);
        first.Observe(plugged: false, 100);
        clock.Advance(TimeSpan.FromHours(5));
        first.Observe(plugged: false, 70);                     // po przerwie, ale stan ten sam i poziom spadł

        clock.Advance(TimeSpan.FromMinutes(3));                // aktualizacja aplikacji – nowy proces
        var second = NewProcess();

        Assert.Equal(TimeSpan.FromHours(5) + TimeSpan.FromMinutes(3), second.Observe(plugged: false, 71));   // +1 pkt – wahanie szacunku
    }

    [Fact]
    public void ChangeWhileNotWatching_GivesUnknownStart()
    {
        var first = NewProcess();
        first.Observe(plugged: true, 60);
        clock.Advance(Sync);
        first.Observe(plugged: false, 60);

        clock.Advance(TimeSpan.FromHours(2));                  // telefon wyłączony, potem włączony na ładowarce
        Assert.Null(NewProcess().Observe(plugged: true, 55));
    }

    [Fact]
    public void ChargedWhileNotWatching_GivesUnknownStart_EvenIfUnpluggedAgain()
    {
        var first = NewProcess();
        first.Observe(plugged: true, 90);
        clock.Advance(Sync);
        first.Observe(plugged: false, 90);
        clock.Advance(Sync);
        first.Observe(plugged: false, 30);                     // najniższy widziany poziom: 30%

        // Wyłączony telefon naładowany do 80% i odłączony – program nie widział żadnej zmiany.
        clock.Advance(TimeSpan.FromHours(6));
        var second = NewProcess();

        Assert.Null(second.Observe(plugged: false, 80));
        clock.Advance(Sync);
        Assert.Null(second.Observe(plugged: false, 80));       // nieznany początek zostaje do następnej zmiany
    }

    [Fact]
    public void ChangeAfterLongGapInTheSameProcess_GivesUnknownStart()
    {
        var tracker = NewProcess();
        tracker.Observe(plugged: true, 90);
        clock.Advance(PowerSourceTracker.MaxGap + TimeSpan.FromSeconds(1));   // agent stał, ekran otwarty rzadko

        Assert.Null(tracker.Observe(plugged: false, 88));
    }

    [Fact]
    public void File_IgnoresGarbage_AndRoundTrips()
    {
        File.WriteAllText(FilePath, "{ to nie jest JSON");
        var store = new PowerSourceFile(FilePath);
        Assert.Null(store.Load());

        var record = new PowerSourceRecord(false, T0, 42);
        store.Save(record);
        Assert.Equal(record, new PowerSourceFile(FilePath).Load());
        Assert.False(File.Exists(FilePath + ".tmp"));
        Assert.Null(new PowerSourceFile(Path.Combine(directory.FullName, "brak", "plik.json")).Load());
    }
}
