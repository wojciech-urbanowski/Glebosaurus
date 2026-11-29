using System.Text;
using Glebosaurus.Core.Cloud;
using static Glebosaurus.Core.Mail.MailLayout;
using static Glebosaurus.Core.Mail.MailText;

namespace Glebosaurus.Core.Mail;

public static partial class MailTemplates
{
    private const string DevicesTitle = "Urządzenia";

    /// <summary>
    /// Sekcja „Urządzenia” raportu (pod czujnikami): karta na telefon i Raspberry Pi z baterią, temperaturą i czasem pracy
    /// (telefon także czas na baterii) z ostatniego sygnału życia. Ostrzeżenia to te same zdania co na ekranie telefonu i w panelu WWW (<see cref="AgentDevice"/>).
    /// </summary>
    private static void AppendDevices(StringBuilder text, StringBuilder rows, IReadOnlyList<DeviceSnapshot> devices, DateTimeOffset now)
    {
        if (devices.Count == 0) return;
        text.AppendLine();
        text.AppendLine(DevicesTitle);
        rows.Append(Section(DevicesTitle));
        foreach (var device in devices)
        {
            var view = Describe(device, now);
            text.AppendLine();
            text.AppendLine($"{device.Name} ({view.Kind}) – {view.Badge.Text}");
            foreach (var line in view.TextLines) text.AppendLine($"  {line}");
            foreach (var warning in view.Warnings)
            foreach (var line in Wrap(warning, 40, "  "))
                text.AppendLine(line);
            text.AppendLine($"  {view.Contact}");
            if (device.Silent) text.AppendLine("  (wartości z ostatniego kontaktu)");

            IReadOnlyList<string> notes = device.Silent ? ["Nie łączy się z chmurą – wartości z ostatniego kontaktu.", .. view.Warnings] : view.Warnings;
            var footer = $"{Capitalize(view.Kind)} · Glebosaurus {device.Status.Version} · {(view.Uptime is { } uptime ? uptime + " · " : "")}{view.Contact}";
            rows.Append(DeviceCard(device.Name, view.Badge, view.Metrics, notes, footer));
        }
    }

    /// <summary>Urządzenia z problemem (milczy albo ostrzeżenie) – liczą się do „Uwag” w pasku i tytule raportu.</summary>
    private static bool HasProblem(DeviceSnapshot device) => device.Silent || AgentDevice.Warnings(device.Status).Count > 0;

    /// <summary>Kolejność w sekcji: milczące, z ostrzeżeniem, reszta.</summary>
    private static int DevicePriority(DeviceSnapshot device) =>
        device.Silent ? 0 : AgentDevice.Warnings(device.Status).Count > 0 ? 1 : 2;

    /// <param name="Uptime">Czas pracy do szarego wiersza karty (ten, którego nie ma w liczbach).</param>
    private sealed record DeviceView(
        string Kind, (string Text, Tone Tone) Badge, IReadOnlyList<DeviceMetric> Metrics, IReadOnlyList<string> TextLines,
        IReadOnlyList<string> Warnings, string Contact, string? Uptime);

    private static DeviceView Describe(DeviceSnapshot device, DateTimeOffset now)
    {
        var status = device.Status;
        var warnings = AgentDevice.Warnings(status);
        // Czasy pracy z chwili synchronizacji – u łączącego się urządzenia doliczony czas od niej, u milczącego z ostatniego
        // kontaktu (karta to zaznacza).
        var sinceReport = device.Silent || now < device.LastSeenAt ? TimeSpan.Zero : now - device.LastSeenAt;
        var uptimeParts = AgentDevice.UptimeParts(status, sinceReport);
        var uptime = uptimeParts.Count > 0 ? string.Join(", ", uptimeParts) : null;
        List<DeviceMetric> metrics;
        List<string> lines;
        string? footerUptime;
        if (status.Platform == "android")
        {
            var lowBattery = status.BatteryPercent is { } percent && percent < AgentDevice.LowBatteryPercent && status.Charging != true;
            var badTemperature = status.BatteryTemperatureCelsius is { } celsius
                                 && (celsius >= AgentDevice.HotBatteryCelsius || celsius < AgentDevice.ColdBatteryCelsius);
            var powerSince = AgentDevice.Elapsed(status.PowerChangedSecondsAgo, sinceReport);
            var charger = status.Charging switch { true => "tak", false => "nie", null => "–" };
            metrics =
            [
                new("Bateria", Percent(status.BatteryPercent), lowBattery),
                new("Temperatura", Celsius(status.BatteryTemperatureCelsius), badTemperature),
                // Na baterii – jak długo (czas od odłączenia ładowarki), inaczej czy jest ładowarka.
                status.Charging == false && powerSince is { } onBattery
                    ? new DeviceMetric("Na baterii", AgentDevice.Duration(onBattery), false)
                    : new DeviceMetric("Ładowarka", charger, false)
            ];
            var power = status.Charging switch { true => "na ładowarce", false => "bez ładowarki", null => null };
            // Z czasem zasilania w osobnym wierszu – wiersze wersji tekstowej mają najwyżej 40 znaków.
            lines = power is not null && powerSince is { } span
                ? [$"bateria {Percent(status.BatteryPercent)}", $"{power} od {AgentDevice.Duration(span)}"]
                : [$"bateria {Percent(status.BatteryPercent)}" + (power is null ? "" : $", {power}")];
            lines.Add($"temp. akumulatora {Celsius(status.BatteryTemperatureCelsius)}");
            footerUptime = uptime;
        }
        else
        {
            var hot = status.CpuTemperatureCelsius is >= AgentDevice.HotCpuCelsius;
            metrics = [new("Temp. procesora", Celsius(status.CpuTemperatureCelsius), hot), new("Zasilanie", "zasilacz", false)];
            // Trzecia kolumna jest wolna – czas od włączenia; czas programu w szarym wierszu.
            if (AgentDevice.Elapsed(status.BootedSecondsAgo, sinceReport) is { } booted)
                metrics.Add(new("Włączony", AgentDevice.Duration(booted), false));
            lines = [$"temp. procesora {Celsius(status.CpuTemperatureCelsius)}", "bez baterii (zasilacz)"];
            footerUptime = AgentDevice.Elapsed(status.AgentStartedSecondsAgo, sinceReport) is { } started
                ? $"program od {AgentDevice.Duration(started)}"
                : null;
        }
        lines.AddRange(uptimeParts);

        var reported = status.BatteryPercent is not null || status.BatteryTemperatureCelsius is not null || status.CpuTemperatureCelsius is not null;
        (string, Tone) badge = device.Silent ? ("milczy", Grey)
            : warnings.Count > 0 ? ("uwaga", Amber)
            : reported ? ("OK", Green)
            : ("brak danych", Grey);
        var contact = $"{(device.Silent ? "ostatni kontakt" : "kontakt")} {Age(now, device.LastSeenAt)}";
        return new(AgentDevice.Kind(status.Platform), badge, metrics, lines, warnings, contact, footerUptime);
    }

    private static string Celsius(double? value) => value is { } v ? AgentDevice.Celsius(v) : "–";
}
