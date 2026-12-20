using System.Windows.Media;

namespace LlanoCool.UI;

/// <summary>Dark theme tokens. Series colors are the first three slots of a CVD-validated categorical palette (dark steps).</summary>
internal static class Theme
{
    private static SolidColorBrush B(uint rgb)
    {
        var b = new SolidColorBrush(Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        b.Freeze();
        return b;
    }

    public static readonly SolidColorBrush Surface = B(0x191919);
    public static readonly SolidColorBrush Card = B(0x202020);
    public static readonly SolidColorBrush Grid = B(0x303030);
    public static readonly SolidColorBrush Axis = B(0x4a4a4a);
    public static readonly SolidColorBrush TextPrimary = B(0xefefef);
    public static readonly SolidColorBrush TextSecondary = B(0x9c9c9c);

    public static readonly SolidColorBrush Cpu = B(0x338ced);   // slot 1 blue
    public static readonly SolidColorBrush Gpu = B(0xe76624);   // slot 2 orange
    public static readonly SolidColorBrush Fan = B(0x00a888);   // slot 3 aqua
    public static readonly SolidColorBrush Critical = B(0xdc3c3d);

    public static readonly Typeface Font = new("Segoe UI");
    public static readonly Typeface FontBold = new(new FontFamily("Segoe UI"), System.Windows.FontStyles.Normal, System.Windows.FontWeights.SemiBold, System.Windows.FontStretches.Normal);
}
