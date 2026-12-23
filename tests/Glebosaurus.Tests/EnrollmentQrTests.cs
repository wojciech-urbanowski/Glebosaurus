using Glebosaurus.Agent;
using QRCoder;

namespace Glebosaurus.Tests;

/// <summary>Kod QR w konsoli (<c>cloud agent</c> i <c>cloud web-link</c> bez <c>--qr</c>).</summary>
public class EnrollmentQrTests
{
    [Theory]
    [InlineData("glebosaurus://enroll?url=https%3A%2F%2Fabcdefghijklmnopqrst.supabase.co&key=sb_publishable_AbC-12_x&code=KOD2PROBNY3")]
    [InlineData("https://example.github.io/Glebosaurus/#url=https%3A%2F%2Fabcdefghijklmnopqrst.supabase.co&key=sb_publishable_AbC-12_x")]
    public void Text_DrawsLightModules_SoCodeIsDarkOnLightInDarkTerminal(string link)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(link, QRCodeGenerator.ECCLevel.M);
        var dark = data.ModuleMatrix;   // z marginesem; true = ciemny moduł

        var lines = EnrollmentQr.Text(link).Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')).ToArray();

        Assert.Equal((dark.Count + 1) / 2, lines.Length);   // jeden znak = dwa moduły w pionie
        for (var y = 0; y < dark.Count; y++)
        {
            var line = lines[y / 2];
            Assert.Equal(dark.Count, line.Length);
            for (var x = 0; x < dark.Count; x++)
            {
                // Znak rysuje jasny kolor tekstu, więc ma go dostać jasny moduł, a ciemny ma zostać tłem.
                var drawn = line[x] is '█' || line[x] == (y % 2 == 0 ? '▀' : '▄');
                Assert.True(drawn != dark[y][x], $"moduł ({x}, {y}) ma odwrotny kolor");
            }
        }
    }
}
