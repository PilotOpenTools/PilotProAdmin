using System.Text;
using ProAdmin.Types;

namespace ProAdmin.Tests;

public class TypeIconsTests
{
    private static string B64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    private static readonly string Svg = B64("<?xml version=\"1.0\"?><svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 16 16\"/>");
    private static readonly string Png = Convert.ToBase64String(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 13, 10, 26, 10, 0 });

    [Fact]
    public void DataUri_DetectsFormat()
    {
        Assert.StartsWith("data:image/svg+xml;base64,", TypeIcons.DataUri(Svg));
        Assert.StartsWith("data:image/png;base64,", TypeIcons.DataUri(Png));
        Assert.Null(TypeIcons.DataUri(null));
        Assert.Null(TypeIcons.DataUri("не base64"));
        Assert.Null(TypeIcons.DataUri(B64("просто текст")));
    }

    [Fact]
    public void Normalize_AcceptsSvgPngAndEmpty()
    {
        Assert.Equal(Svg, TypeIcons.Normalize(" " + Svg + " "));
        Assert.Equal(Png, TypeIcons.Normalize(Png));
        Assert.Null(TypeIcons.Normalize(""));
    }

    [Fact]
    public void Normalize_AcceptsSvgWithLongPreamble()
    {
        // Редакторы кладут перед корнем комментарии и DOCTYPE - длиннее пары килобайт тоже.
        var icon = B64("<?xml version=\"1.0\"?><!--" + new string('x', 4000) + "--><svg xmlns=\"http://www.w3.org/2000/svg\"/>");
        Assert.StartsWith("data:image/svg+xml;base64,", TypeIcons.DataUri(icon));
        Assert.Equal(icon, TypeIcons.Normalize(icon));
    }

    [Fact]
    public void Normalize_RejectsBadIcons()
    {
        Assert.Throws<TypesFormatException>(() => TypeIcons.Normalize("###"));
        Assert.Throws<TypesFormatException>(() => TypeIcons.Normalize(B64("просто текст")));
        var big = "<svg>" + new string(' ', TypeIcons.MaxBytes) + "</svg>";
        Assert.Throws<TypesFormatException>(() => TypeIcons.Normalize(B64(big)));
    }
}
