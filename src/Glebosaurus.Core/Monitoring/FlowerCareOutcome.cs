using Glebosaurus.Core.Config;
using Glebosaurus.Core.Domain;
using Glebosaurus.FlowerCare;

namespace Glebosaurus.Core.Monitoring;

/// <summary>Wynik sesji Flower Care jako wynik odczytu zbieracza – wspólne dla radia Shiny (Windows, Linux) i Androida.</summary>
public static class FlowerCareOutcome
{
    /// <summary>Granice historii na sesję (<see cref="FlowerCareHistoryOptions.Default"/>).</summary>
    public static FlowerCareHistoryOptions HistoryOptions => FlowerCareHistoryOptions.Default;

    /// <summary>
    /// Historia urwana, zanim sesja przeczytała choć jeden brakujący rekord: pomiar bieżący i tak zapisujemy, jeśli ostatni
    /// znany odczyt jest najwyżej tyle wstecz (zwykła praca – odstęp odczytów to ok. 2 h, w czujniku zostaje rekord, dwa).
    /// Przy dłuższej luce zapis „teraz” przesunąłby ostatni znany odczyt i reszta luki przepadłaby – wtedy to porażka
    /// odczytu, a następne połączenie zacznie od tej samej granicy.
    /// </summary>
    public static readonly TimeSpan SkippableHistory = TimeSpan.FromHours(3);

    /// <summary>
    /// Pełna historia – odczyt z pomiarem bieżącym. Niepełna (porcja, zerwane połączenie) – <see cref="SensorReadFailure.Incomplete"/>
    /// z przeczytanym odcinkiem bez pomiaru bieżącego: odcinek jest ciągły od ostatniego znanego odczytu, więc po jego zapisaniu
    /// następne połączenie czyta dalej; pomiar „teraz” zapisany obok przeskoczyłby resztę luki (zbieracz wraca po 2 min).
    /// </summary>
    /// <param name="historySince">Ostatni znany odczyt czujnika podany sesji (null – czujnik bez odczytów).</param>
    /// <param name="connectedAt">Chwila połączenia – czas stanu bieżącego.</param>
    public static SensorReadOutcome From(SensorConfig sensor, FlowerCareResult result, DateTimeOffset? historySince, DateTimeOffset connectedAt,
        int? signalDbm)
    {
        var earlier = result.History.Select(h => Reading(h.At, h.Values, null)).ToArray();
        if (result.HistoryPending is not { } pending || (earlier.Length == 0 && historySince is { } since && connectedAt - since <= SkippableHistory))
        {
            IReadOnlyList<string> notes = result.HistoryPending is { } skipped
                ? [.. result.Notes, $"historia czujnika nieodczytana ({skipped}) – pomiar bieżący zapisany, rekordy z ostatnich godzin zostają w czujniku"]
                : result.Notes;
            return new(sensor, Reading(connectedAt, result.Current, result.BatteryPercent), SensorReadFailure.None)
            {
                Earlier = earlier, SignalDbm = signalDbm, Notes = notes
            };
        }
        return earlier.Length > 0
            ? new(sensor, null, SensorReadFailure.Incomplete, $"historia czujnika czytana porcjami ({pending})")
                { Earlier = earlier, SignalDbm = signalDbm, Notes = result.Notes }
            : new(sensor, null, SensorReadFailure.Error,
                $"historia czujnika nieodczytana ({pending}) – pomiar bieżący odłożony, żeby nie przeskoczyć zaległych rekordów")
                { SignalDbm = signalDbm, Notes = result.Notes };
    }

    public static SensorReading Reading(DateTimeOffset at, FlowerCareValues values, int? batteryPercent) =>
        new(at, values.MoisturePercent, values.TemperatureTenths / 10m, batteryPercent)
        {
            LightLux = values.LightLux, ConductivityMicroSiemens = values.ConductivityMicroSiemens
        };
}
