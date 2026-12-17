namespace Benson.Core.Models;

public readonly record struct PointD(double X, double Y)
{
    public static readonly PointD Zero = new(0, 0);

    public double DistanceTo(PointD other) => double.Hypot(X - other.X, Y - other.Y);
}

public readonly record struct SizeD(double Width, double Height)
{
    public static readonly SizeD Zero = new(0, 0);
}

public readonly record struct RectD(double X, double Y, double Width, double Height)
{
    public static readonly RectD Empty = new(0, 0, 0, 0);

    public double Left => X;
    public double Top => Y;
    public double Right => X + Width;
    public double Bottom => Y + Height;
    public double MidX => X + Width * 0.5;
    public double MidY => Y + Height * 0.5;
    public PointD Center => new(MidX, MidY);
    public bool IsEmpty => Width <= 0 || Height <= 0;
    public double Area => IsEmpty ? 0 : Width * Height;

    public bool Contains(PointD p) => p.X >= X && p.X <= Right && p.Y >= Y && p.Y <= Bottom;

    public bool Contains(double px, double py) => px >= X && px <= Right && py >= Y && py <= Bottom;

    public RectD InsetBy(double dx, double dy) => new(X + dx, Y + dy, Math.Max(0, Width - 2 * dx), Math.Max(0, Height - 2 * dy));

    public RectD Intersect(RectD other)
    {
        var x1 = Math.Max(Left, other.Left);
        var y1 = Math.Max(Top, other.Top);
        var x2 = Math.Min(Right, other.Right);
        var y2 = Math.Min(Bottom, other.Bottom);
        return x2 > x1 && y2 > y1 ? new RectD(x1, y1, x2 - x1, y2 - y1) : Empty;
    }

    public bool Intersects(RectD other) => !Intersect(other).IsEmpty;
}

public readonly record struct RectI(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;
    public int Bottom => Y + Height;
    public RectD ToRectD() => new(X, Y, Width, Height);
}
