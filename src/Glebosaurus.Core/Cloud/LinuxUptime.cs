using System.Globalization;

namespace Glebosaurus.Core.Cloud;

/// <summary>
/// Czas od uruchomienia systemu na Linuksie (Raspberry Pi) do sygnału życia (<see cref="AgentStatus.BootedSecondsAgo"/>):
/// pierwsza liczba z <c>/proc/uptime</c> (sekundy, z ułamkiem). Plik czyta każdy użytkownik.
/// </summary>
public static class LinuxUptime
{
    public const string DefaultPath = "/proc/uptime";

    /// <summary>Pełne sekundy od uruchomienia systemu albo null (brak pliku, brak dostępu, zła treść). Nigdy nie rzuca –
    /// wołana przy każdej synchronizacji, a jej brak nie może jej zatrzymać.</summary>
    /// <param name="path">Plik z czasem pracy (testy podstawiają własny).</param>
    public static long? Seconds(string path = DefaultPath)
    {
        string text;
        try { text = File.ReadAllText(path); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        var first = text.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return double.TryParse(first, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var seconds)
               && seconds is >= 0 and < 1e10
            ? (long)seconds
            : null;
    }
}
