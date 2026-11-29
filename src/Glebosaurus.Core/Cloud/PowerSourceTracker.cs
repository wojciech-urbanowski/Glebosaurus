using System.Text.Json;

namespace Glebosaurus.Core.Cloud;

/// <summary>Zapamiętany stan zasilania telefonu – przeżywa restart procesu (aktualizacja APK) i telefonu.</summary>
/// <param name="Plugged">Na ładowarce.</param>
/// <param name="Since">Od kiedy (czas ścienny); null – stan trwa od nieznanej chwili (program nie widział zmiany).</param>
/// <param name="LowestPercent">Na baterii: najniższy widziany poziom baterii. Jeśli po przerwie w obserwacji poziom jest wyraźnie
/// wyższy, telefon był w tym czasie ładowany (np. wyłączony na ładowarce) i <see cref="Since"/> przestaje obowiązywać.</param>
public sealed record PowerSourceRecord(bool Plugged, DateTimeOffset? Since, int? LowestPercent);

public interface IPowerSourceStore
{
    /// <summary>Ostatni zapis albo null (brak, nieczytelny). Nie rzuca.</summary>
    PowerSourceRecord? Load();

    /// <summary>Zapis; błąd zapisu jest pomijany (najwyżej po restarcie czas nie będzie znany). Nie rzuca.</summary>
    void Save(PowerSourceRecord record);
}

/// <summary>
/// Od kiedy telefon jest na baterii albo na ładowarce (<see cref="AgentStatus.PowerChangedSecondsAgo"/>). Android nie podaje
/// tego w publicznym API (statystyki baterii wymagają uprawnień systemowych), więc agent sam śledzi zmianę „podłączony /
/// odłączony” przy każdym odczycie stanu baterii (co synchronizację, ok. 90 s – z taką dokładnością). Zmiana widziana z
/// przerwą w obserwacji (program nie działał, telefon był wyłączony, dłużej niż <see cref="MaxGap"/> bez odczytu) daje
/// nieznany początek – czas wraca dopiero po następnej zmianie widzianej na bieżąco.
/// </summary>
public sealed class PowerSourceTracker(IPowerSourceStore store, TimeProvider clock)
{
    /// <summary>Dłuższa przerwa między odczytami stanu – zmiana mogła nastąpić dowolnie wcześniej.</summary>
    public static readonly TimeSpan MaxGap = TimeSpan.FromMinutes(10);

    /// <summary>Wzrost poziomu baterii o więcej (po przerwie, bez ładowarki) – telefon był w tym czasie ładowany. Zapas na
    /// wahania szacunku poziomu.</summary>
    public const int ChargedMarginPercent = 2;

    private readonly Lock gate = new();
    private PowerSourceRecord? current;
    private DateTimeOffset? observedAt;

    /// <summary>Odczyt stanu baterii: zapamiętuje zmianę i zwraca, od ilu trwa obecny stan zasilania (null – nie wiadomo).</summary>
    /// <param name="batteryPercent">Poziom baterii (null – nieznany).</param>
    public TimeSpan? Observe(bool plugged, int? batteryPercent)
    {
        lock (gate)
        {
            var now = clock.GetUtcNow();
            var gap = observedAt is not { } last || now - last > MaxGap || now < last;
            var previous = observedAt is null ? store.Load() : current;
            var next = Next(previous, plugged, batteryPercent, now, gap);
            observedAt = now;
            if (next != previous) store.Save(next);
            current = next;
            return next.Since is { } since && now >= since ? now - since : null;
        }
    }

    private static PowerSourceRecord Next(PowerSourceRecord? previous, bool plugged, int? percent, DateTimeOffset now, bool gap)
    {
        if (previous is null) return Fresh(plugged, null, percent);
        if (previous.Plugged != plugged) return Fresh(plugged, gap ? null : now, percent);
        if (plugged) return previous;
        if (gap && percent is { } level && previous.LowestPercent is { } lowest && level > lowest + ChargedMarginPercent)
            return Fresh(false, null, percent);
        return percent is { } p && (previous.LowestPercent is null || p < previous.LowestPercent)
            ? previous with { LowestPercent = p }
            : previous;
    }

    private static PowerSourceRecord Fresh(bool plugged, DateTimeOffset? since, int? percent) => new(plugged, since, plugged ? null : percent);
}

/// <summary>Stan zasilania w małym pliku JSON (na telefonie w katalogu aplikacji). Zapis przez plik tymczasowy – urwany zapis
/// nie zostawia połowy pliku.</summary>
public sealed class PowerSourceFile(string path) : IPowerSourceStore
{
    public string Path { get; } = path;

    public PowerSourceRecord? Load()
    {
        try
        {
            return File.Exists(Path) ? JsonSerializer.Deserialize(File.ReadAllText(Path), CloudJsonContext.Default.PowerSourceRecord) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public void Save(PowerSourceRecord record)
    {
        var temporary = Path + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(record, CloudJsonContext.Default.PowerSourceRecord));
            File.Move(temporary, Path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Najwyżej po restarcie czas zasilania nie będzie znany.
        }
    }
}
