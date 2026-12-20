using System.Drawing;

namespace Lumina.Services;

internal static class TrayPlacement
{
    // All coordinates, including negative screen origins, are desktop pixels.
    internal static bool Matches(Rectangle icon, Point? click)
    {
        if (icon.Width is < 4 or > 300 || icon.Height is < 4 or > 300) return false;
        icon.Inflate(6, 6);
        return click == null || icon.Contains(click.Value);
    }

    internal static Point Place(Rectangle area, Rectangle anchor, Size size, double scale)
    {
        int gap = (int)Math.Round(8 * scale);
        int x = anchor.Left + anchor.Width / 2;
        int y = anchor.Top + anchor.Height / 2;
        int left = x - size.Width / 2;
        int top = y - size.Height / 2;
        // A visible side taskbar lies outside the work area. For auto-hide,
        // use the closest edge. An overflow icon anchors to its own bounds.
        bool side = (x < area.Left || x >= area.Right) && y >= area.Top && y < area.Bottom;
        if (!side && area.Contains(x, y))
            side = Math.Min(x - area.Left, area.Right - x) < Math.Min(y - area.Top, area.Bottom - y);
        if (side)
            left = x < area.Left + area.Width / 2 ? anchor.Right + gap : anchor.Left - gap - size.Width;
        else
            top = y < area.Top + area.Height / 2 ? anchor.Bottom + gap : anchor.Top - gap - size.Height;

        return new Point(
            Math.Clamp(left, area.Left + gap, Math.Max(area.Left + gap, area.Right - gap - size.Width)),
            Math.Clamp(top, area.Top + gap, Math.Max(area.Top + gap, area.Bottom - gap - size.Height)));
    }
}
