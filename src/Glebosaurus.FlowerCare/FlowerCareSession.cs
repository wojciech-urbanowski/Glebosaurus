using System.Globalization;

namespace Glebosaurus.FlowerCare;

/// <summary>Pomiar z historii czujnika z czasem przeliczonym na zegar rzeczywisty.</summary>
public sealed record FlowerCareHistoryReading(DateTimeOffset At, FlowerCareValues Values);

/// <summary>Wynik jednej sesji z czujnikiem Flower Care.</summary>
/// <param name="History">Rekordy z pamięci czujnika nowsze niż ostatni znany odczyt, od najstarszego – zawsze ciągły odcinek
/// od tej granicy (przy niepełnej historii brakuje tylko nowszych rekordów).</param>
/// <param name="StoredRecords">Ile rekordów czujnik trzyma w pamięci (historii nie kasujemy).</param>
public sealed record FlowerCareResult(
    FlowerCareValues Current, int BatteryPercent, string Firmware, IReadOnlyList<FlowerCareHistoryReading> History,
    int StoredRecords, IReadOnlyList<string> Notes)
{
    /// <summary>
    /// null – historia doczytana do najnowszego rekordu. Inaczej powód, dla którego sesja skończyła ją wcześniej (koniec porcji
    /// albo zerwane połączenie): <see cref="History"/> to wtedy najstarsza część brakujących rekordów, a nowsze zostają w
    /// czujniku dla następnego połączenia.
    /// </summary>
    public string? HistoryPending { get; init; }
}

/// <summary>Granice pobierania historii.</summary>
/// <param name="MaxRecords">Najdalej tyle rekordów (godzinnych) wstecz od najnowszego; starsze z luki zostają w czujniku. 0 – bez historii.</param>
/// <param name="Budget">
/// Porcja jednego połączenia: po tylu sekundach od początku sesji nie prosimy o kolejny rekord (każdy to zapis i odczyt GATT),
/// a resztę bierze następne połączenie. Co najmniej jeden brakujący rekord sesja czyta zawsze.
/// </param>
public sealed record FlowerCareHistoryOptions(int MaxRecords, TimeSpan Budget)
{
    /// <summary>10 dób godzinnych rekordów; porcja – 6 s od początku sesji (ARCHITEKTURA.md, fakty o czujniku).</summary>
    public static FlowerCareHistoryOptions Default { get; } = new(240, TimeSpan.FromSeconds(6));

    public static FlowerCareHistoryOptions None { get; } = new(0, TimeSpan.Zero);
}

/// <summary>
/// Sesja odczytu czujnika Flower Care na już połączonym kanale GATT: bateria i firmware, pomiar bieżący (po przełączeniu w
/// tryb odczytu), potem historia – brakujące rekordy od najstarszego do najnowszego.
/// <para>
/// Historii nie kasujemy (zostaje też dla aplikacji Flower Care), więc czujnik trzyma coraz więcej rekordów, a sesja czyta
/// tylko te nowsze niż ostatni znany odczyt. Czas rekordu to sekundy od startu czujnika (włożenia baterii); na zegar
/// rzeczywisty przelicza go zegar czujnika odczytany w tej samej sesji. Który koniec pamięci jest najnowszy, rozstrzyga
/// zegar: najnowszy rekord ma czas nie późniejszy niż zegar czujnika i najwyżej <see cref="NewestRecordMaxAge"/> starszy
/// (czujnik zapisuje rekord co godzinę).
/// </para>
/// <para>
/// Najstarszy brakujący rekord sesja wskazuje z odstępu godzinnego i sprawdza sąsiadów, potem czyta ku najnowszemu. Dzięki tej
/// kolejności sesja skończona porcją albo zerwanym połączeniem oddaje ciągły odcinek od granicy – po jego zapisaniu „ostatni
/// znany odczyt” nie przeskakuje luki i następne połączenie czyta dalej. Idąc ku nowszym, czas musi rosnąć – rekord z
/// mniejszym czasem znaczy, że wcześniejsze pochodzą sprzed wymiany baterii (zegar liczył wtedy od innej chwili); szacunek
/// nie sięga dalej niż do pierwszego rekordu obecnego startu.
/// </para>
/// </summary>
public sealed class FlowerCareSession(IGattClient gatt, TimeProvider clock, Action<string>? log = null)
{
    /// <summary>Najnowszy rekord nie może być starszy (czujnik zapisuje co godzinę; zapas na opóźnienie zapisu).</summary>
    public static readonly TimeSpan NewestRecordMaxAge = TimeSpan.FromMinutes(90);

    /// <summary>
    /// Rekord najwyżej o tyle późniejszy od ostatniego znanego odczytu jest już w bazie: czas rekordu liczony w każdej sesji od
    /// nowa różni się o sekundy (opóźnienie odczytu zegara, zegary agentów), a granicą bywa rekord zapisany z poprzedniej
    /// porcji. Rekord tuż po odczycie bieżącym i tak nic nie wnosi.
    /// </summary>
    public static readonly TimeSpan SameReadingTolerance = TimeSpan.FromMinutes(2);

    /// <summary>Czujnik zapisuje rekord co godzinę, pierwszy – godzinę po starcie.</summary>
    private const int RecordSpacingSeconds = 3600;

    private long started;

    /// <param name="historySince">Czas ostatniego znanego odczytu czujnika: starsze rekordy już są w bazie. null – czujnik
    /// bez odczytów: historia do granicy z <paramref name="options"/>.</param>
    public async Task<FlowerCareResult> ReadAsync(DateTimeOffset? historySince, FlowerCareHistoryOptions options, CancellationToken cancellationToken)
    {
        started = clock.GetTimestamp();
        var notes = new List<string>();
        var (battery, firmware) = FlowerCareProtocol.ParseFirmware(await ReadAsync(FlowerCareProtocol.DataService, FlowerCareProtocol.FirmwareCharacteristic, cancellationToken));
        Log($"bateria {battery}%, firmware {firmware}");

        await gatt.WriteAsync(FlowerCareProtocol.DataService, FlowerCareProtocol.CommandCharacteristic, FlowerCareProtocol.RealtimeModeCommand, cancellationToken);
        var current = FlowerCareProtocol.ParseRealtime(await ReadAsync(FlowerCareProtocol.DataService, FlowerCareProtocol.RealtimeCharacteristic, cancellationToken));
        if (current.Problem() is { } problem) throw new InvalidDataException($"Pomiar bieżący poza zakresem: {problem}.");
        Log("pomiar bieżący odczytany");

        var result = new FlowerCareResult(current, battery, firmware, [], 0, notes);
        return options.MaxRecords <= 0 ? result : await ReadHistoryAsync(result, historySince, options, notes, cancellationToken);
    }

    private async Task<FlowerCareResult> ReadHistoryAsync(FlowerCareResult result, DateTimeOffset? since, FlowerCareHistoryOptions options,
        List<string> notes, CancellationToken cancellationToken)
    {
        var history = new List<FlowerCareHistoryReading>();
        var count = 0;
        int? left = null;           // brakujące rekordy jeszcze nieprzeczytane (gdy już wiadomo, ile ich jest)
        try
        {
            await gatt.WriteAsync(FlowerCareProtocol.HistoryService, FlowerCareProtocol.HistoryControlCharacteristic, FlowerCareProtocol.HistoryModeCommand, cancellationToken);
            count = FlowerCareProtocol.ParseHistoryCount(await ReadAsync(FlowerCareProtocol.HistoryService, FlowerCareProtocol.HistoryDataCharacteristic, cancellationToken));
            var deviceTime = FlowerCareProtocol.ParseDeviceTime(await ReadAsync(FlowerCareProtocol.HistoryService, FlowerCareProtocol.DeviceTimeCharacteristic, cancellationToken));
            var clockAt = clock.GetUtcNow();
            Log($"historia: {count} rekordów w pamięci, zegar czujnika {deviceTime} s od startu");
            if (count == 0) return result;

            DateTimeOffset WallTime(FlowerCareHistoryRecord record) =>
                DateTimeOffset.FromUnixTimeSeconds(clockAt.ToUnixTimeSeconds() - (long)(deviceTime - record.SecondsSinceBoot));
            bool CouldBeNewest(FlowerCareHistoryRecord record) =>
                record.SecondsSinceBoot <= deviceTime && deviceTime - record.SecondsSinceBoot <= NewestRecordMaxAge.TotalSeconds;

            var read = new Dictionary<int, FlowerCareHistoryRecord>();
            async Task<FlowerCareHistoryRecord> AtIndexAsync(int index)
            {
                if (read.TryGetValue(index, out var known)) return known;
                return read[index] = await RecordAsync(index, cancellationToken);
            }

            // Który koniec pamięci jest najnowszy – po zegarze (opis klasy).
            var first = await AtIndexAsync(0);
            var last = await AtIndexAsync(count - 1);
            FlowerCareHistoryRecord newest;
            if (CouldBeNewest(first) && (!CouldBeNewest(last) || first.SecondsSinceBoot >= last.SecondsSinceBoot)) newest = first;
            else if (CouldBeNewest(last)) newest = last;
            else
            {
                notes.Add($"historia pominięta: żaden koniec pamięci ({count} rekordów) nie jest świeżym rekordem według zegara czujnika ({deviceTime} s; rekordy {first.SecondsSinceBoot} i {last.SecondsSinceBoot} s)");
                return result with { StoredRecords = count };
            }
            // Rekord o „back” pozycji starszy od najnowszego.
            var step = newest.Index == 0 ? 1 : -1;
            Task<FlowerCareHistoryRecord> BackAsync(int back) => AtIndexAsync(newest.Index + back * step);

            var boundary = since + SameReadingTolerance;
            bool Missing(FlowerCareHistoryRecord record) => boundary is not { } known || WallTime(record) > known;
            if (!Missing(newest)) return result with { StoredRecords = count };

            // Najstarszy brakujący rekord: szacunek z odstępu godzinnego, nie dalej niż granica wstecz i pierwszy rekord tego
            // startu czujnika; potem sprawdzenie sąsiadów (rekord musi być brakujący i z tego startu – starszy od najnowszego).
            var reach = Math.Min(count - 1, options.MaxRecords - 1);
            var sinceStart = Math.Max(0, (int)(newest.SecondsSinceBoot / RecordSpacingSeconds) - 1);
            var estimate = boundary is { } bound
                ? (int)Math.Min(int.MaxValue, Math.Ceiling((WallTime(newest) - bound).TotalSeconds / RecordSpacingSeconds) - 1)
                : sinceStart;
            var wanted = Math.Min(estimate, sinceStart);
            var back = Math.Clamp(wanted, 0, reach);
            var record = await BackAsync(back);
            while (back > 0 && !(record.SecondsSinceBoot < newest.SecondsSinceBoot && Missing(record))) record = await BackAsync(--back);
            while (back < reach)
            {
                var older = await BackAsync(back + 1);
                if (older.SecondsSinceBoot >= record.SecondsSinceBoot || !Missing(older)) break;
                record = older;
                back++;
            }
            if (back == reach && reach < wanted)
                notes.Add(reach < count - 1
                    ? $"historia sięga najwyżej {reach + 1} rekordów wstecz – starsze z luki zostają w czujniku i nie trafią do bazy"
                    : $"pamięć czujnika ma tylko {count} rekordów – wcześniejszych godzin z luki w niej nie ma");
            Log(string.Create(CultureInfo.InvariantCulture,
                $"historia: brakuje {back + 1} rekordów, od #{record.Index} ({WallTime(record):yyyy-MM-dd HH:mm} UTC) ku najnowszemu"));

            Add(record);
            left = back;
            while (back > 0)
            {
                if (clock.GetElapsedTime(started) >= options.Budget)
                {
                    Log($"historia: koniec porcji po {history.Count} rekordach, zostało {back}");
                    return result with { History = history, StoredRecords = count, HistoryPending = $"koniec porcji, zostało ok. {back} rekordów" };
                }
                var next = await BackAsync(--back);
                if (next.SecondsSinceBoot <= record.SecondsSinceBoot)
                {
                    notes.Add($"rekordy historii przed #{next.Index} pochodzą sprzed wymiany baterii – pominięte");
                    history.Clear();
                }
                record = next;
                Add(record);
                left = back;
                if (history.Count % 25 == 0) Log($"historia: {history.Count} rekordów");
            }
            Log($"historia: {history.Count} rekordów, do najnowszego");
            return result with { History = history, StoredRecords = count };

            void Add(FlowerCareHistoryRecord added)
            {
                if (added.Values.Problem() is { } problem) notes.Add($"rekord historii {added.Index} pominięty: {problem}");
                else history.Add(new(WallTime(added), added.Values));
            }
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            // Zerwane połączenie (Shiny: „A task was canceled.”), brak odpowiedzi albo zła ramka: przeczytane rekordy zostają.
            Log($"historia przerwana po {history.Count} rekordach: {e.GetType().Name}: {e.Message}");
            var remaining = left is { } known ? $", zostało ok. {known} rekordów" : "";
            return result with { History = history, StoredRecords = count, HistoryPending = $"połączenie przerwane w trakcie historii ({e.Message}){remaining}" };
        }
    }

    private async Task<FlowerCareHistoryRecord> RecordAsync(int index, CancellationToken cancellationToken)
    {
        await gatt.WriteAsync(FlowerCareProtocol.HistoryService, FlowerCareProtocol.HistoryControlCharacteristic,
            FlowerCareProtocol.HistoryEntryCommand(index), cancellationToken);
        return FlowerCareProtocol.ParseHistoryRecord(index,
            await ReadAsync(FlowerCareProtocol.HistoryService, FlowerCareProtocol.HistoryDataCharacteristic, cancellationToken));
    }

    private Task<byte[]> ReadAsync(string service, string characteristic, CancellationToken cancellationToken) =>
        gatt.ReadAsync(service, characteristic, cancellationToken);

    private void Log(string message) =>
        log?.Invoke(string.Create(CultureInfo.InvariantCulture, $"+{clock.GetElapsedTime(started).TotalSeconds:0.00} s {message}"));
}
