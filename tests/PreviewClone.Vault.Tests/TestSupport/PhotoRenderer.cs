using PreviewClone.Core.Documents;
using PreviewClone.Core.Geometry;

namespace PreviewClone.Vault.Tests.TestSupport;

/// <summary>
/// Renders a "phone photo" of a signature: the signature (rotated by <see cref="SkewDegrees"/>) is drawn on a sheet of
/// paper, the sheet is seen by a pinhole camera (tilted, principal point at the image centre), lit unevenly, sprinkled with
/// specks and Gaussian noise, and quantised to BGRA8.
/// </summary>
internal sealed class PhotoRenderer
{
    public int Width { get; init; } = 1280;

    public int Height { get; init; } = 960;

    public double PaperWidth { get; init; } = 900;

    public double PaperHeight { get; init; } = 640;

    public double SkewDegrees { get; init; } = 4;

    public double TiltXDegrees { get; init; } = 16;

    public double TiltYDegrees { get; init; } = -11;

    public double RollDegrees { get; init; } = 6;

    public double Focal { get; init; } = 1400;

    public double Distance { get; init; } = 1350;

    public double Noise { get; init; } = 0.02;

    public bool DrawSignature { get; init; } = true;

    public int Specks { get; init; } = 25;

    /// <summary>When true the paper fills the whole frame (flat scan: no perspective, no background).</summary>
    public bool FlatScan { get; init; }

    public PointD[] TrueCorners { get; private set; } = [];

    /// <summary>Gets the paper → signature-frame transform (inverse of the placement).</summary>
    public Matrix2D PaperToSignature { get; private set; } = Matrix2D.Identity;

    public ImageFrameBuffer Render(SyntheticSignature signature)
    {
        // Place the signature (centre of its ink box) at the paper centre, rotated by the skew.
        var ink = signature.InkBounds;
        var placement = Matrix2D.CreateTranslation(-ink.Center.X, -ink.Center.Y)
            * Matrix2D.CreateRotation(SkewDegrees)
            * Matrix2D.CreateTranslation(PaperWidth / 2, PaperHeight / 2);
        PaperToSignature = placement.Invert();

        // Paper ink coverage at 2 px per paper unit.
        const int Oversample = 2;
        var mapW = (int)(PaperWidth * Oversample);
        var mapH = (int)(PaperHeight * Oversample);
        var coverage = new float[mapW * mapH];
        var mapToPaper = Matrix2D.CreateScale(1.0 / Oversample);
        if (DrawSignature)
        {
            signature.Rasterize(coverage, mapW, mapH, mapToPaper * PaperToSignature, 1.0 / Oversample);
        }

        var random = new Random(1234);
        for (var s = 0; s < Specks; s++)
        {
            var c = new PointD(30 + (random.NextDouble() * (PaperWidth - 60)), 30 + (random.NextDouble() * (PaperHeight - 60)));
            if (signature.SignedDistance(PaperToSignature.Transform(c)) < 15)
            {
                continue;
            }

            for (var dy = -3; dy <= 3; dy++)
            {
                for (var dx = -3; dx <= 3; dx++)
                {
                    var x = (int)(c.X * Oversample) + dx;
                    var y = (int)(c.Y * Oversample) + dy;
                    if (x >= 0 && y >= 0 && x < mapW && y < mapH)
                    {
                        var d = new PointD((x + 0.5) / Oversample, (y + 0.5) / Oversample).DistanceTo(c);
                        coverage[(y * mapW) + x] = Math.Max(coverage[(y * mapW) + x], (float)Math.Clamp(0.5 - ((d - 0.9) * Oversample), 0, 1));
                    }
                }
            }
        }

        var imageToPaper = FlatScan ? FlatMapping() : CameraMapping();
        var pixels = new byte[Width * Height * 4];
        var noise = new Random(99);
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                double value = 0;
                for (var sy = 0; sy < 2; sy++)
                {
                    for (var sx = 0; sx < 2; sx++)
                    {
                        var p = imageToPaper(new PointD(x + 0.25 + (0.5 * sx), y + 0.25 + (0.5 * sy)));
                        if (p.X >= 0 && p.Y >= 0 && p.X < PaperWidth && p.Y < PaperHeight)
                        {
                            var cov = SampleMap(coverage, mapW, mapH, p.X * Oversample, p.Y * Oversample);
                            value += (0.9 * (1 - cov)) + (0.12 * cov);
                        }
                        else
                        {
                            value += 0.3 + (0.03 * Math.Sin(x * 0.05) * Math.Cos(y * 0.07));
                        }
                    }
                }

                value /= 4;
                var light = FlatScan ? 0.8 + (0.2 * x / Width) : 0.58 + (0.42 * Math.Exp(-(Math.Pow((x - 950) / 900.0, 2) + Math.Pow((y - 200) / 800.0, 2))));
                value = (value * light) + (Noise * Gaussian(noise));
                var v = (byte)Math.Clamp((int)Math.Round(value * 255), 0, 255);
                var o = ((y * Width) + x) * 4;
                pixels[o] = v;
                pixels[o + 1] = v;
                pixels[o + 2] = (byte)Math.Min(255, v + 3);
                pixels[o + 3] = 255;
            }
        }

        return new ImageFrameBuffer(Width, Height, Width * 4, PixelFormatKind.Bgra8Premultiplied, pixels);
    }

    private Func<PointD, PointD> FlatMapping()
    {
        var sx = PaperWidth / Width;
        var sy = PaperHeight / Height;
        TrueCorners = [new(0, 0), new(Width, 0), new(Width, Height), new(0, Height)];
        return p => new PointD(p.X * sx, p.Y * sy);
    }

    private Func<PointD, PointD> CameraMapping()
    {
        var r = Mat3.RotZ(RollDegrees) * Mat3.RotY(TiltYDegrees) * Mat3.RotX(TiltXDegrees);
        var t = new[] { 25.0, -15.0, Distance };
        var offset = r.Apply(-PaperWidth / 2, -PaperHeight / 2, 0);
        var cx = Width / 2.0;
        var cy = Height / 2.0;

        // H = K [r1 r2 t'] maps paper (u, v, 1) to image.
        var h = new Mat3(
            (Focal * r[0, 0]) + (cx * r[2, 0]), (Focal * r[0, 1]) + (cx * r[2, 1]), (Focal * (t[0] + offset[0])) + (cx * (t[2] + offset[2])),
            (Focal * r[1, 0]) + (cy * r[2, 0]), (Focal * r[1, 1]) + (cy * r[2, 1]), (Focal * (t[1] + offset[1])) + (cy * (t[2] + offset[2])),
            r[2, 0], r[2, 1], t[2] + offset[2]);
        var inv = h.Inverse();
        TrueCorners = [h.Project(0, 0), h.Project(PaperWidth, 0), h.Project(PaperWidth, PaperHeight), h.Project(0, PaperHeight)];
        return p => inv.Project(p.X, p.Y);
    }

    private static double SampleMap(float[] map, int w, int h, double x, double y)
    {
        var fx = x - 0.5;
        var fy = y - 0.5;
        var x0 = Math.Clamp((int)Math.Floor(fx), 0, w - 1);
        var y0 = Math.Clamp((int)Math.Floor(fy), 0, h - 1);
        var x1 = Math.Min(w - 1, x0 + 1);
        var y1 = Math.Min(h - 1, y0 + 1);
        var tx = Math.Clamp(fx - x0, 0, 1);
        var ty = Math.Clamp(fy - y0, 0, 1);
        var top = map[(y0 * w) + x0] + ((map[(y0 * w) + x1] - map[(y0 * w) + x0]) * tx);
        var bottom = map[(y1 * w) + x0] + ((map[(y1 * w) + x1] - map[(y1 * w) + x0]) * tx);
        return top + ((bottom - top) * ty);
    }

    private static double Gaussian(Random random)
    {
        var u1 = 1.0 - random.NextDouble();
        var u2 = random.NextDouble();
        return Math.Sqrt(-2 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2);
    }

    private readonly struct Mat3
    {
        private readonly double[] m;

        public Mat3(double a, double b, double c, double d, double e, double f, double g, double h, double i) => m = [a, b, c, d, e, f, g, h, i];

        public double this[int r, int c] => m[(r * 3) + c];

        public static Mat3 RotX(double deg)
        {
            var (s, c) = Math.SinCos(deg * Math.PI / 180);
            return new Mat3(1, 0, 0, 0, c, -s, 0, s, c);
        }

        public static Mat3 RotY(double deg)
        {
            var (s, c) = Math.SinCos(deg * Math.PI / 180);
            return new Mat3(c, 0, s, 0, 1, 0, -s, 0, c);
        }

        public static Mat3 RotZ(double deg)
        {
            var (s, c) = Math.SinCos(deg * Math.PI / 180);
            return new Mat3(c, -s, 0, s, c, 0, 0, 0, 1);
        }

        public static Mat3 operator *(Mat3 x, Mat3 y)
        {
            var r = new double[9];
            for (var i = 0; i < 3; i++)
            {
                for (var j = 0; j < 3; j++)
                {
                    r[(i * 3) + j] = (x[i, 0] * y[0, j]) + (x[i, 1] * y[1, j]) + (x[i, 2] * y[2, j]);
                }
            }

            return new Mat3(r[0], r[1], r[2], r[3], r[4], r[5], r[6], r[7], r[8]);
        }

        public double[] Apply(double x, double y, double z) =>
            [(m[0] * x) + (m[1] * y) + (m[2] * z), (m[3] * x) + (m[4] * y) + (m[5] * z), (m[6] * x) + (m[7] * y) + (m[8] * z)];

        public PointD Project(double x, double y)
        {
            var v = Apply(x, y, 1);
            return new PointD(v[0] / v[2], v[1] / v[2]);
        }

        public Mat3 Inverse()
        {
            var (a, b, c, d, e, f, g, h, i) = (m[0], m[1], m[2], m[3], m[4], m[5], m[6], m[7], m[8]);
            var det = (a * ((e * i) - (f * h))) - (b * ((d * i) - (f * g))) + (c * ((d * h) - (e * g)));
            return new Mat3(
                ((e * i) - (f * h)) / det, ((c * h) - (b * i)) / det, ((b * f) - (c * e)) / det,
                ((f * g) - (d * i)) / det, ((a * i) - (c * g)) / det, ((c * d) - (a * f)) / det,
                ((d * h) - (e * g)) / det, ((b * g) - (a * h)) / det, ((a * e) - (b * d)) / det);
        }
    }
}
