using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace BackupToGoogleDrive;

internal enum TrayMood { Idle, Syncing, Done, Held, Error, Paused }

// The app icon with a badge in the corner, drawn once at startup. Syncing spins.
internal sealed class TrayIcons
{
    private const int Size = 64;
    private static readonly Point Center = new(45, 45);
    private const double Radius = 17;

    private readonly Dictionary<TrayMood, WindowIcon[]> _icons = [];

    public TrayIcons()
    {
        using var stream = AssetLoader.Open(new Uri("avares://BackupToGoogleDrive/Assets/BackupToGoogleDrive.png"));
        using var app = new Bitmap(stream);
        _icons[TrayMood.Idle] = [Draw(app, null)];
        _icons[TrayMood.Syncing] = [.. Enumerable.Range(0, Frames).Select(i => Draw(app, c => Spinner(c, i * 360.0 / Frames)))];
        _icons[TrayMood.Done] = [Draw(app, Tick)];
        _icons[TrayMood.Held] = [Draw(app, c => Glyph(c, Color.Parse("#F59E0B"), "!"))];
        _icons[TrayMood.Error] = [Draw(app, c => Glyph(c, Color.Parse("#DC2626"), "!"))];
        _icons[TrayMood.Paused] = [Draw(app, PauseBars)];
    }

    public const int Frames = 8;

    public WindowIcon Get(TrayMood mood, int frame = 0)
    {
        var icons = _icons[mood];
        return icons[frame % icons.Length];
    }

    private static WindowIcon Draw(Bitmap app, Action<DrawingContext>? badge)
    {
        using var target = new RenderTargetBitmap(new PixelSize(Size, Size));
        using (var context = target.CreateDrawingContext())
        {
            context.DrawImage(app, new Rect(0, 0, Size, Size));
            badge?.Invoke(context);
        }
        var png = new MemoryStream();
        target.Save(png, PngBitmapEncoderOptions.Default);
        png.Position = 0;
        return new WindowIcon(png);
    }

    // A white ring around every badge, so it stands out from the green tile.
    private static void Disc(DrawingContext context, Color color) =>
        context.DrawEllipse(new SolidColorBrush(color), new Pen(Brushes.White, 3), Center, Radius, Radius);

    private static void Spinner(DrawingContext context, double degrees)
    {
        Disc(context, Color.Parse("#2563EB"));
        // A three-quarter arc that turns a little each frame.
        const double r = 9;
        Point At(double a) => new(Center.X + r * Math.Cos(a * Math.PI / 180), Center.Y + r * Math.Sin(a * Math.PI / 180));
        var arc = new StreamGeometry();
        using (var g = arc.Open())
        {
            g.BeginFigure(At(degrees), false);
            g.ArcTo(At(degrees + 270), new Size(r, r), 0, true, SweepDirection.Clockwise);
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(Brushes.White, 4, lineCap: PenLineCap.Round), arc);
    }

    private static void Tick(DrawingContext context)
    {
        Disc(context, Color.Parse("#16A34A"));
        var tick = new StreamGeometry();
        using (var g = tick.Open())
        {
            g.BeginFigure(new Point(37, 45), false);
            g.LineTo(new Point(43, 51));
            g.LineTo(new Point(53, 39));
            g.EndFigure(false);
        }
        context.DrawGeometry(null, new Pen(Brushes.White, 4.5, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round), tick);
    }

    private static void PauseBars(DrawingContext context)
    {
        Disc(context, Color.Parse("#6B7280"));
        var pen = new Pen(Brushes.White, 4.5, lineCap: PenLineCap.Round);
        context.DrawLine(pen, new Point(41, 38), new Point(41, 52));
        context.DrawLine(pen, new Point(49, 38), new Point(49, 52));
    }

    private static void Glyph(DrawingContext context, Color color, string text)
    {
        Disc(context, color);
        var glyph = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            new Typeface("Segoe UI", FontStyle.Normal, FontWeight.Black), 26, Brushes.White);
        context.DrawText(glyph, new Point(Center.X - glyph.Width / 2, Center.Y - glyph.Height / 2));
    }
}
