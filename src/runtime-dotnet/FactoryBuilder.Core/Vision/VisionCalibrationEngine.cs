using System.Text.Json;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Core.Vision;

public sealed record CalibrationPointPair(
    int Index,
    double PixelU,
    double PixelV,
    double WorldXMm,
    double WorldYMm);

public sealed record VisionWorldOffset(
    double DxMm,
    double DyMm,
    double DThetaDeg,
    double EuclideanMm);

public sealed class VisionCalibrationMatrix
{
    public string EquipmentId { get; set; } = "Default";
    public double OriginPixelU { get; set; } = 120.0;
    public double OriginPixelV { get; set; } = 90.0;

    // 2x3 Affine Matrix mapping centered pixel (du, dv) -> world (X_mm, Y_mm)
    public double M00 { get; set; } = 0.010;
    public double M01 { get; set; } = 0.000;
    public double M10 { get; set; } = 0.000;
    public double M11 { get; set; } = 0.010;
    public double TxMm { get; set; } = 0.0;
    public double TyMm { get; set; } = 0.0;

    public double ScaleUmPerPxX { get; set; } = 10.0;
    public double ScaleUmPerPxY { get; set; } = 10.0;
    public double CameraRotationDeg { get; set; } = 0.0;
    public double RmsErrorMm { get; set; } = 0.0;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
    public List<CalibrationPointPair> CalibrationPoints { get; set; } = [];

    public (double WorldX, double WorldY) MapPixelToWorld(double u, double v)
    {
        var du = u - OriginPixelU;
        var dv = v - OriginPixelV;
        return (
            M00 * du + M01 * dv + TxMm,
            M10 * du + M11 * dv + TyMm);
    }

    public VisionWorldOffset ComputeCompensation(
        double detectedU,
        double detectedV,
        double refU,
        double refV,
        double detectedAngleDeg,
        double refAngleDeg)
    {
        var du = detectedU - refU;
        var dv = detectedV - refV;
        var dxMm = M00 * du + M01 * dv;
        var dyMm = M10 * du + M11 * dv;
        var dTheta = NormalizeAngleDeg(detectedAngleDeg - refAngleDeg);
        var norm = Math.Sqrt(dxMm * dxMm + dyMm * dyMm);
        return new VisionWorldOffset(
            Math.Round(dxMm, 4),
            Math.Round(dyMm, 4),
            Math.Round(dTheta, 4),
            Math.Round(norm, 4));
    }

    private static double NormalizeAngleDeg(double deg)
    {
        while (deg > 180.0) deg -= 360.0;
        while (deg < -180.0) deg += 360.0;
        return deg;
    }

    /// <summary>
    /// Solves the N-Point (minimum 3 non-collinear points) Hand-Eye 2D Affine Transformation Matrix
    /// using Least-Squares Normal Equations (A^T * A) * x = A^T * b.
    /// </summary>
    public static VisionCalibrationMatrix SolveFromPoints(
        string equipmentId,
        IReadOnlyList<CalibrationPointPair> points,
        double originU = 120.0,
        double originV = 90.0)
    {
        if (points.Count < 3)
        {
            throw new ArgumentException("At least 3 non-collinear calibration point pairs are required for (X, Y, Theta) Hand-Eye calibration.");
        }

        double[,] ata = new double[3, 3];
        double[] atbx = new double[3];
        double[] atby = new double[3];

        foreach (var p in points)
        {
            var du = p.PixelU - originU;
            var dv = p.PixelV - originV;
            ReadOnlySpan<double> row = [du, dv, 1.0];

            for (var r = 0; r < 3; r++)
            {
                for (var c = 0; c < 3; c++)
                {
                    ata[r, c] += row[r] * row[c];
                }
                atbx[r] += row[r] * p.WorldXMm;
                atby[r] += row[r] * p.WorldYMm;
            }
        }

        var solX = SolveLinear3x3((double[,])ata.Clone(), atbx);
        var solY = SolveLinear3x3((double[,])ata.Clone(), atby);

        var m00 = solX[0];
        var m01 = solX[1];
        var tx = solX[2];
        var m10 = solY[0];
        var m11 = solY[1];
        var ty = solY[2];

        var scaleXUm = Math.Sqrt(m00 * m00 + m10 * m10) * 1000.0;
        var scaleYUm = Math.Sqrt(m01 * m01 + m11 * m11) * 1000.0;
        var rotDeg = Math.Atan2(m10, m00) * (180.0 / Math.PI);

        var mat = new VisionCalibrationMatrix
        {
            EquipmentId = equipmentId,
            OriginPixelU = originU,
            OriginPixelV = originV,
            M00 = Math.Round(m00, 7),
            M01 = Math.Round(m01, 7),
            M10 = Math.Round(m10, 7),
            M11 = Math.Round(m11, 7),
            TxMm = Math.Round(tx, 5),
            TyMm = Math.Round(ty, 5),
            ScaleUmPerPxX = Math.Round(scaleXUm, 3),
            ScaleUmPerPxY = Math.Round(scaleYUm, 3),
            CameraRotationDeg = Math.Round(rotDeg, 4),
            UpdatedAtUtc = DateTime.UtcNow,
            CalibrationPoints = points.ToList()
        };

        double sumSqErr = 0;
        foreach (var p in points)
        {
            var (wx, wy) = mat.MapPixelToWorld(p.PixelU, p.PixelV);
            var ex = wx - p.WorldXMm;
            var ey = wy - p.WorldYMm;
            sumSqErr += ex * ex + ey * ey;
        }

        mat.RmsErrorMm = Math.Round(Math.Sqrt(sumSqErr / points.Count), 6);
        return mat;
    }

    public static VisionCalibrationMatrix CreateDefault(string equipmentId)
    {
        // Realistic 10.0 um/px (0.010 mm/px) Telecentric Wafer Align Optics with +1.15 deg camera mounting skew
        const double scale = 0.010;
        var rad = 1.15 * Math.PI / 180.0;
        var cos = Math.Cos(rad) * scale;
        var sin = Math.Sin(rad) * scale;

        var rawOffsets = new (double du, double dv)[]
        {
            (-50.0, -35.0),
            (+50.0, -35.0),
            (+50.0, +35.0),
            (-50.0, +35.0)
        };

        var pts = new List<CalibrationPointPair>(4);
        for (var i = 0; i < rawOffsets.Length; i++)
        {
            var (du, dv) = rawOffsets[i];
            var wx = Math.Round(cos * du - sin * dv, 5);
            var wy = Math.Round(sin * du + cos * dv, 5);
            pts.Add(new CalibrationPointPair(i + 1, 120.0 + du, 90.0 + dv, wx, wy));
        }

        return SolveFromPoints(equipmentId, pts, 120.0, 90.0);
    }

    private static double[] SolveLinear3x3(double[,] a, double[] b)
    {
        var x = (double[])b.Clone();
        for (var k = 0; k < 3; k++)
        {
            var maxRow = k;
            var maxVal = Math.Abs(a[k, k]);
            for (var i = k + 1; i < 3; i++)
            {
                if (Math.Abs(a[i, k]) > maxVal)
                {
                    maxVal = Math.Abs(a[i, k]);
                    maxRow = i;
                }
            }

            if (maxVal < 1e-11)
            {
                throw new InvalidOperationException("Calibration points are collinear or degenerate; cannot invert normal matrix.");
            }

            if (maxRow != k)
            {
                for (var j = k; j < 3; j++) (a[k, j], a[maxRow, j]) = (a[maxRow, j], a[k, j]);
                (x[k], x[maxRow]) = (x[maxRow], x[k]);
            }

            for (var i = k + 1; i < 3; i++)
            {
                var factor = a[i, k] / a[k, k];
                for (var j = k; j < 3; j++) a[i, j] -= factor * a[k, j];
                x[i] -= factor * x[k];
            }
        }

        var res = new double[3];
        for (var i = 2; i >= 0; i--)
        {
            var sum = x[i];
            for (var j = i + 1; j < 3; j++) sum -= a[i, j] * res[j];
            res[i] = sum / a[i, i];
        }
        return res;
    }
}

public sealed class VisionCalibrationStore
{
    private readonly string? _rootDir;

    public VisionCalibrationStore(string? storageRoot)
    {
        if (!string.IsNullOrWhiteSpace(storageRoot))
        {
            _rootDir = Path.Combine(storageRoot, "vision-calibration");
            Directory.CreateDirectory(_rootDir);
        }
    }

    public VisionCalibrationMatrix LoadOrCreate(string equipmentId)
    {
        if (_rootDir is not null)
        {
            var path = GetPath(equipmentId);
            if (File.Exists(path))
            {
                try
                {
                    var json = File.ReadAllText(path);
                    var loaded = JsonSerializer.Deserialize<VisionCalibrationMatrix>(json, EquipmentProject.JsonOptions);
                    if (loaded is not null) return loaded;
                }
                catch
                {
                    // Fall back to default if corrupt
                }
            }
        }

        var created = VisionCalibrationMatrix.CreateDefault(equipmentId);
        Save(created);
        return created;
    }

    public void Save(VisionCalibrationMatrix matrix)
    {
        if (_rootDir is null) return;
        var path = GetPath(matrix.EquipmentId);
        var json = JsonSerializer.Serialize(matrix, EquipmentProject.JsonOptions);
        File.WriteAllText(path, json);
    }

    private string GetPath(string equipmentId)
    {
        var safe = string.Concat(equipmentId.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-'));
        return Path.Combine(_rootDir!, $"{safe}.calibration.json");
    }
}
