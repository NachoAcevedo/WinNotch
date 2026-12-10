using System.Windows;

namespace WinNotch.Helpers;

/// <summary>
/// Attached glyph for card tabs. The tab Header stays a string (tooltip and
/// plugins that look tabs up by title); the template draws this glyph instead.
/// </summary>
public static class CardTabIcon
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.RegisterAttached(
        "Glyph", typeof(string), typeof(CardTabIcon), new PropertyMetadata(null));

    public static string? GetGlyph(DependencyObject obj) => (string?)obj.GetValue(GlyphProperty);
    public static void SetGlyph(DependencyObject obj, string? value) => obj.SetValue(GlyphProperty, value);
}
