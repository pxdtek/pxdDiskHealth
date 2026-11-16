using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using ShapePath = Avalonia.Controls.Shapes.Path;

namespace pxdDiskHealth;

/// <summary>
/// pxd Disk Health's icon: a white drive with its platter and arm, and a neon check badge, on a lime-to-emerald tile.
/// Drawn from vector shapes so it stays crisp at every size; used for the window and the exe's .ico.
/// </summary>
public static class BrandIcon
{
    public static Control Build(double size)
    {
        var a = new Canvas { Width = 100, Height = 100 };
        IBrush B(string c) => new SolidColorBrush(Color.Parse(c));
        void Stroke(string data, string color, double width) =>
            a.Children.Add(new ShapePath { Data = Geometry.Parse(data), Stroke = B(color), StrokeThickness = width, StrokeLineCap = PenLineCap.Round, StrokeJoin = PenLineJoin.Round });
        void Fill(string data, string color) => a.Children.Add(new ShapePath { Data = Geometry.Parse(data), Fill = B(color) });

        // Drive body.
        Fill("M28,8 H72 Q81,8 81,17 V83 Q81,92 72,92 H28 Q19,92 19,83 V17 Q19,8 28,8 Z", "#FFFFFF");
        // Platter, hub and the read arm.
        Stroke("M29,41 A21,21 0 1 1 71,41 A21,21 0 1 1 29,41 Z", "#46566A", 4.5);
        Fill("M44,41 A6,6 0 1 1 56,41 A6,6 0 1 1 44,41 Z", "#46566A");
        Stroke("M31,80 L46,55", "#46566A", 5);
        Fill("M26,80 A5,5 0 1 1 36,80 A5,5 0 1 1 26,80 Z", "#46566A");
        // Health badge: a neon check.
        Fill("M56,76 A20,20 0 1 1 96,76 A20,20 0 1 1 56,76 Z", "#1A2430");
        Stroke("M56,76 A20,20 0 1 1 96,76 A20,20 0 1 1 56,76 Z", "#FFFFFF", 3.5);
        Stroke("M66,76 L73,83 L86,68", "#19F58C", 6);
        return Tile(size, "#C3CEDB", "#46566A", a, 0.11);
    }
    public static RenderTargetBitmap Render(int size)
    {
        var c = Build(size);
        c.Measure(new Size(size, size));
        c.Arrange(new Rect(0, 0, size, size));
        var bitmap = new RenderTargetBitmap(new PixelSize(size, size), new Vector(96, 96));
        bitmap.Render(c);
        return bitmap;
    }

    public static WindowIcon Window(int size = 64) => new(Render(size));

    /// <summary>Writes a multi-size .ico (PNG entries) for the exe, or a 256 px PNG when the path ends in .png.</summary>
    public static void Write(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        if (path.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
        {
            using var png = File.Create(path);
            Render(256).Save(png, PngBitmapEncoderOptions.Default);
            return;
        }

        int[] sizes = [16, 20, 24, 32, 40, 48, 64, 128, 256];
        var images = sizes.Select(s =>
        {
            using var ms = new MemoryStream();
            Render(s).Save(ms, PngBitmapEncoderOptions.Default);
            return ms.ToArray();
        }).ToList();
        using var w = new BinaryWriter(File.Create(path));
        w.Write((short)0);
        w.Write((short)1);
        w.Write((short)sizes.Length);
        var offset = 6 + 16 * sizes.Length;
        for (var i = 0; i < sizes.Length; i++)
        {
            var b = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
            w.Write(b);
            w.Write(b);
            w.Write((byte)0);
            w.Write((byte)0);
            w.Write((short)1);
            w.Write((short)32);
            w.Write(images[i].Length);
            w.Write(offset);
            offset += images[i].Length;
        }

        foreach (var img in images) w.Write(img);
    }

    private static Grid Tile(double size, string from, string to, Canvas art, double margin)
    {
        var g = new Grid { Width = size, Height = size };
        g.Children.Add(new Border
        {
            CornerRadius = new CornerRadius(size * 0.22),
            Background = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse(from), 0), new GradientStop(Color.Parse(to), 1) },
            },
        });
        g.Children.Add(new Viewbox { Margin = new Thickness(size * margin), Child = art });
        return g;
    }
}
