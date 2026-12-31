using Microsoft.UI;
using Microsoft.UI.Xaml.Media;

namespace TempMonitor.Converters;

public static class StatusBrushHelper
{
    private static readonly SolidColorBrush GreenBrush = new(ColorHelper.FromArgb(255, 22, 163, 74));  // #16A34A
    private static readonly SolidColorBrush RedBrush = new(ColorHelper.FromArgb(255, 220, 38, 38));   // #DC2626

    public static SolidColorBrush FromConnected(bool connected) => connected ? GreenBrush : RedBrush;
}
