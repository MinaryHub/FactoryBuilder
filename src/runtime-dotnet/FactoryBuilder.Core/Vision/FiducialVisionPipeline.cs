using System.Buffers.Binary;
using System.Diagnostics;
using System.Text.Json;
using FactoryBuilder.Core.Models;

namespace FactoryBuilder.Core.Vision;

public sealed record FiducialMatchResult(
    bool Found,
    double SubPixelU,
    double SubPixelV,
    double ZnccScore,
    double SobelContrast);

public sealed record VisionInspectionRecord(
    string InspectionId,
    DateTime TimestampUtc,
    string EquipmentId,
    string TriggerSource,
    bool Passed,
    string VerdictCode,
    string VerdictDetail,
    double PrimaryU,
    double PrimaryV,
    double PrimaryScore,
    double SecondaryU,
    double SecondaryV,
    double SecondaryScore,
    double CenterU,
    double CenterV,
    double DetectedAngleDeg,
    double OffsetDxMm,
    double OffsetDyMm,
    double OffsetDThetaDeg,
    double EuclideanOffsetMm,
    double ToleranceMm,
    int DefectPixelCount,
    double SobelEdgeStrength,
    double ProcessingTimeMs,
    string? ArchivedBmpFileName);

/// <summary>
/// Synthetic Coaxial Wafer/Die Camera &amp; Sub-Pixel ZNCC Fiducial Vision Alignment Pipeline.
/// Zero external native image dependencies — renders 8-bit sensor frames, runs ZNCC + Sobel + Parabolic sub-pixel
/// peak interpolation, burns RGB diagnostic overlays into uncompressed 24-bit BMP images, and archives NG frames.
/// </summary>
public static class FiducialVisionProcessor
{
    public const int FrameWidth = 240;
    public const int FrameHeight = 180;
    public const double RefLeftFiducialU = 76.0;
    public const double RefLeftFiducialV = 90.0;
    public const double RefRightFiducialU = 164.0;
    public const double RefRightFiducialV = 90.0;
    public const double RefCenterU = 120.0;
    public const double RefCenterV = 90.0;

    private const int TemplateSize = 21; // 21x21 odd crosshair kernel
    private static readonly double[] CrosshairKernel = BuildCrosshairTemplate();

    private static double[] BuildCrosshairTemplate()
    {
        var tpl = new double[TemplateSize * TemplateSize];
        var half = TemplateSize / 2.0 - 0.5;
        for (var y = 0; y < TemplateSize; y++)
        {
            for (var x = 0; x < TemplateSize; x++)
            {
                var dx = Math.Abs(x - half);
                var dy = Math.Abs(y - half);
                var armX = dy <= 1.6 && dx <= 8.5;
                var armY = dx <= 1.6 && dy <= 8.5;
                var ring = Math.Abs(Math.Sqrt((x - half) * (x - half) + (y - half) * (y - half)) - 6.5) <= 1.0;
                tpl[y * TemplateSize + x] = (armX || armY) ? 235.0 : (ring ? 185.0 : 72.0);
            }
        }
        return tpl;
    }

    public static byte[] RenderSyntheticDieFrame(
        double shiftPxU,
        double shiftPxV,
        double angleDeg,
        bool injectSurfaceDefect = false,
        bool occludeFiducial = false,
        int seed = 42)
    {
        var buf = new byte[FrameWidth * FrameHeight];
        var rng = new Random(seed);
        var rad = angleDeg * Math.PI / 180.0;
        var cos = Math.Cos(-rad);
        var sin = Math.Sin(-rad);

        for (var y = 0; y < FrameHeight; y++)
        {
            for (var x = 0; x < FrameWidth; x++)
            {
                // Transform camera pixel (x, y) into die-local coordinates relative to shifted center
                var rx = x - (RefCenterU + shiftPxU);
                var ry = y - (RefCenterV + shiftPxV);
                var lx = rx * cos - ry * sin;
                var ly = rx * sin + ry * cos;

                double intensity;
                var inDieBody = Math.Abs(lx) <= 72.0 && Math.Abs(ly) <= 52.0;
                var inDieBorder = Math.Abs(lx) <= 75.0 && Math.Abs(ly) <= 55.0;

                if (!inDieBorder)
                {
                    // Silicon dicing street background with subtle grid texture
                    intensity = 34.0 + ((x % 12 == 0 || y % 12 == 0) ? 8.0 : 0.0);
                }
                else if (!inDieBody)
                {
                    // Metallic seal-ring / kerf border
                    intensity = 152.0;
                }
                else
                {
                    // Active silicon die surface
                    intensity = 72.0;

                    // Left (-44, 0) and Right (+44, 0) Precision Crosshair Fiducials
                    intensity = Math.Max(intensity, EvalSmoothCrosshair(lx + 44.0, ly, occludeFiducial));
                    intensity = Math.Max(intensity, EvalSmoothCrosshair(lx - 44.0, ly, false));

                    // Bond pad array top & bottom rows
                    if (Math.Abs(Math.Abs(ly) - 38.0) <= 3.2 && Math.Abs(lx) <= 58.0)
                    {
                        var padMod = Math.Abs((lx + 60.0) % 10.0 - 5.0);
                        if (padMod <= 2.4) intensity = 165.0;
                    }

                    // Active circuit zone subtle pattern
                    if (Math.Abs(lx) <= 24.0 && Math.Abs(ly) <= 24.0)
                    {
                        intensity = 80.0 + ((int)(Math.Abs(lx) * 0.5) % 2 == 0 ? 4.0 : 0.0);
                    }

                    // Optional foreign particle / chipping scratch inside active circuit zone
                    if (injectSurfaceDefect)
                    {
                        var distParticle = Math.Sqrt((lx - 5.0) * (lx - 5.0) + (ly + 4.0) * (ly + 4.0));
                        var onScratch = Math.Abs(lx * 0.55 - ly - 2.0) <= 1.4 && Math.Abs(lx) <= 14.0;
                        if (distParticle <= 4.5 || onScratch)
                        {
                            intensity = 14.0; // Dark chipping / particle contamination
                        }
                    }
                }

                // Coaxial illumination vignette + shot noise
                var vig = 1.0 - 0.06 * ((rx * rx + ry * ry) / (120.0 * 120.0));
                var noisy = intensity * vig + (rng.NextDouble() - 0.5) * 5.0;
                buf[y * FrameWidth + x] = (byte)Math.Clamp((int)Math.Round(noisy), 0, 255);
            }
        }

        return buf;
    }

    private static double EvalSmoothCrosshair(double dx, double dy, bool occluded)
    {
        if (occluded) return 68.0; // Missing / etched-away fiducial fault
        var ax = Math.Abs(dx);
        var ay = Math.Abs(dy);

        double val = 72.0;
        if (ax <= 8.5 && ay <= 2.2)
        {
            var edgeWeight = Math.Clamp(2.1 - ay, 0.0, 1.0) * Math.Clamp(8.8 - ax, 0.0, 1.0);
            val = Math.Max(val, 72.0 + 165.0 * edgeWeight);
        }
        if (ay <= 8.5 && ax <= 2.2)
        {
            var edgeWeight = Math.Clamp(2.1 - ax, 0.0, 1.0) * Math.Clamp(8.8 - ay, 0.0, 1.0);
            val = Math.Max(val, 72.0 + 165.0 * edgeWeight);
        }

        var r = Math.Sqrt(dx * dx + dy * dy);
        if (Math.Abs(r - 6.5) <= 1.3)
        {
            val = Math.Max(val, 72.0 + 110.0 * Math.Clamp(1.3 - Math.Abs(r - 6.5), 0.0, 1.0));
        }
        return val;
    }

    /// <summary>
    /// Runs ZNCC template matching inside [roiCenterU +/- searchRadius, roiCenterV +/- searchRadius]
    /// followed by 2D parabolic sub-pixel peak refinement.
    /// </summary>
    public static FiducialMatchResult MatchFiducialSubPixel(
        ReadOnlySpan<byte> image,
        int roiCenterU,
        int roiCenterV,
        int searchRadius = 24)
    {
        var halfTpl = TemplateSize / 2;
        var minCx = Math.Max(halfTpl + 1, roiCenterU - searchRadius);
        var maxCx = Math.Min(FrameWidth - halfTpl - 2, roiCenterU + searchRadius);
        var minCy = Math.Max(halfTpl + 1, roiCenterV - searchRadius);
        var maxCy = Math.Min(FrameHeight - halfTpl - 2, roiCenterV + searchRadius);

        // Precompute template zero-mean & norm
        double tplMean = 0;
        for (var i = 0; i < CrosshairKernel.Length; i++) tplMean += CrosshairKernel[i];
        tplMean /= CrosshairKernel.Length;

        double tplNormSq = 0;
        var tplZero = new double[CrosshairKernel.Length];
        for (var i = 0; i < CrosshairKernel.Length; i++)
        {
            var d = CrosshairKernel[i] - tplMean;
            tplZero[i] = d;
            tplNormSq += d * d;
        }

        var gridW = maxCx - minCx + 1;
        var gridH = maxCy - minCy + 1;
        var scoreMap = new double[gridW * gridH];

        var bestGx = 0;
        var bestGy = 0;
        var bestScore = -1.0;

        for (var gy = 0; gy < gridH; gy++)
        {
            var cy = minCy + gy;
            for (var gx = 0; gx < gridW; gx++)
            {
                var cx = minCx + gx;
                var score = ComputeZnccAt(image, cx - halfTpl, cy - halfTpl, tplZero, tplNormSq);
                scoreMap[gy * gridW + gx] = score;
                if (score > bestScore)
                {
                    bestScore = score;
                    bestGx = gx;
                    bestGy = gy;
                }
            }
        }

        double subDx = 0.0;
        double subDy = 0.0;
        if (bestGx > 0 && bestGx < gridW - 1)
        {
            var left = scoreMap[bestGy * gridW + (bestGx - 1)];
            var mid = scoreMap[bestGy * gridW + bestGx];
            var right = scoreMap[bestGy * gridW + (bestGx + 1)];
            var denom = 2.0 * (left - 2.0 * mid + right);
            if (Math.Abs(denom) > 1e-9) subDx = Math.Clamp((left - right) / denom, -0.6, 0.6);
        }

        if (bestGy > 0 && bestGy < gridH - 1)
        {
            var up = scoreMap[(bestGy - 1) * gridW + bestGx];
            var mid = scoreMap[bestGy * gridW + bestGx];
            var down = scoreMap[(bestGy + 1) * gridW + bestGx];
            var denom = 2.0 * (up - 2.0 * mid + down);
            if (Math.Abs(denom) > 1e-9) subDy = Math.Clamp((up - down) / denom, -0.6, 0.6);
        }

        var refinedU = minCx + bestGx + subDx;
        var refinedV = minCy + bestGy + subDy;
        var sobel = ComputeSobelStrength(image, (int)Math.Round(refinedU), (int)Math.Round(refinedV), 10);

        return new FiducialMatchResult(
            bestScore >= 0.65,
            Math.Round(refinedU, 3),
            Math.Round(refinedV, 3),
            Math.Round(Math.Max(0.0, bestScore), 4),
            Math.Round(sobel, 2));
    }

    private static double ComputeZnccAt(ReadOnlySpan<byte> img, int x0, int y0, double[] tplZero, double tplNormSq)
    {
        var n = TemplateSize * TemplateSize;
        double sumImg = 0;
        for (var ty = 0; ty < TemplateSize; ty++)
        {
            var rowOff = (y0 + ty) * FrameWidth + x0;
            for (var tx = 0; tx < TemplateSize; tx++)
            {
                sumImg += img[rowOff + tx];
            }
        }
        var meanImg = sumImg / n;

        double num = 0;
        double imgNormSq = 0;
        var idx = 0;
        for (var ty = 0; ty < TemplateSize; ty++)
        {
            var rowOff = (y0 + ty) * FrameWidth + x0;
            for (var tx = 0; tx < TemplateSize; tx++)
            {
                var diff = img[rowOff + tx] - meanImg;
                num += diff * tplZero[idx++];
                imgNormSq += diff * diff;
            }
        }

        var denom = Math.Sqrt(imgNormSq * tplNormSq);
        return denom > 1e-9 ? num / denom : 0.0;
    }

    public static double ComputeSobelStrength(ReadOnlySpan<byte> img, int cx, int cy, int radius)
    {
        var x0 = Math.Max(1, cx - radius);
        var x1 = Math.Min(FrameWidth - 2, cx + radius);
        var y0 = Math.Max(1, cy - radius);
        var y1 = Math.Min(FrameHeight - 2, cy + radius);

        double sumMag = 0;
        int count = 0;
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var gx = -img[(y - 1) * FrameWidth + (x - 1)] + img[(y - 1) * FrameWidth + (x + 1)]
                         - 2 * img[y * FrameWidth + (x - 1)] + 2 * img[y * FrameWidth + (x + 1)]
                         - img[(y + 1) * FrameWidth + (x - 1)] + img[(y + 1) * FrameWidth + (x + 1)];

                var gy = -img[(y - 1) * FrameWidth + (x - 1)] - 2 * img[(y - 1) * FrameWidth + x] - img[(y - 1) * FrameWidth + (x + 1)]
                         + img[(y + 1) * FrameWidth + (x - 1)] + 2 * img[(y + 1) * FrameWidth + x] + img[(y + 1) * FrameWidth + (x + 1)];

                sumMag += Math.Sqrt(gx * gx + gy * gy);
                count++;
            }
        }
        return count > 0 ? sumMag / count : 0.0;
    }

    public static int CountSurfaceDefectPixels(ReadOnlySpan<byte> img, double centerU, double centerV)
    {
        var x0 = Math.Clamp((int)Math.Round(centerU - 20), 2, FrameWidth - 3);
        var x1 = Math.Clamp((int)Math.Round(centerU + 20), 2, FrameWidth - 3);
        var y0 = Math.Clamp((int)Math.Round(centerV - 20), 2, FrameHeight - 3);
        var y1 = Math.Clamp((int)Math.Round(centerV + 20), 2, FrameHeight - 3);

        var defectCount = 0;
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                if (img[y * FrameWidth + x] < 42)
                {
                    defectCount++;
                }
            }
        }
        return defectCount;
    }

    /// <summary>
    /// Encodes a 24-bit Uncompressed BMP image with diagnostic ROI boxes, Fiducial crosshairs, and orientation vector overlay.
    /// </summary>
    public static byte[] EncodeAnnotatedBmp(
        ReadOnlySpan<byte> gray,
        FiducialMatchResult left,
        FiducialMatchResult right,
        bool passed,
        int defectPixels)
    {
        var rowStride = (FrameWidth * 3 + 3) & ~3;
        var pixelBytes = rowStride * FrameHeight;
        var totalSize = 54 + pixelBytes;
        var bmp = new byte[totalSize];

        // 14B BITMAPFILEHEADER + 40B BITMAPINFOHEADER
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2, 4), totalSize);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10, 4), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14, 4), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18, 4), FrameWidth);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22, 4), FrameHeight); // Bottom-up standard BMP
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26, 2), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28, 2), 24);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34, 4), pixelBytes);

        // Copy grayscale into 24-bit BGR buffer
        for (var y = 0; y < FrameHeight; y++)
        {
            var bmpRow = FrameHeight - 1 - y;
            var dstOff = 54 + bmpRow * rowStride;
            var srcOff = y * FrameWidth;
            for (var x = 0; x < FrameWidth; x++)
            {
                var g = gray[srcOff + x];
                bmp[dstOff + x * 3 + 0] = g;
                bmp[dstOff + x * 3 + 1] = g;
                bmp[dstOff + x * 3 + 2] = g;
            }
        }

        void SetPixel(int x, int y, byte r, byte g, byte b)
        {
            if (x < 0 || x >= FrameWidth || y < 0 || y >= FrameHeight) return;
            var bmpRow = FrameHeight - 1 - y;
            var off = 54 + bmpRow * rowStride + x * 3;
            bmp[off + 0] = b;
            bmp[off + 1] = g;
            bmp[off + 2] = r;
        }

        void DrawRect(int x0, int y0, int x1, int y1, byte r, byte g, byte b, bool dashed = false)
        {
            for (var x = x0; x <= x1; x++)
            {
                if (!dashed || (x % 4 < 2))
                {
                    SetPixel(x, y0, r, g, b);
                    SetPixel(x, y1, r, g, b);
                }
            }
            for (var y = y0; y <= y1; y++)
            {
                if (!dashed || (y % 4 < 2))
                {
                    SetPixel(x0, y, r, g, b);
                    SetPixel(x1, y, r, g, b);
                }
            }
        }

        void DrawCrosshair(int cx, int cy, int arm, byte r, byte g, byte b)
        {
            for (var d = -arm; d <= arm; d++)
            {
                SetPixel(cx + d, cy, r, g, b);
                SetPixel(cx, cy + d, r, g, b);
            }
            DrawRect(cx - 8, cy - 8, cx + 8, cy + 8, r, g, b);
        }

        void DrawLine(int x0, int y0, int x1, int y1, byte r, byte g, byte b)
        {
            var steps = Math.Max(Math.Abs(x1 - x0), Math.Abs(y1 - y0));
            if (steps == 0) return;
            for (var i = 0; i <= steps; i++)
            {
                var x = (int)Math.Round(x0 + (x1 - x0) * (i / (double)steps));
                var y = (int)Math.Round(y0 + (y1 - y0) * (i / (double)steps));
                SetPixel(x, y, r, g, b);
            }
        }

        // Draw Search ROIs (Cyan)
        DrawRect(52, 66, 100, 114, 56, 189, 248, dashed: true);
        DrawRect(140, 66, 188, 114, 56, 189, 248, dashed: true);

        // Draw Reference Target Center (Subtle Yellow Cross)
        DrawCrosshair((int)RefCenterU, (int)RefCenterV, 5, 250, 204, 21);

        byte cr = passed ? (byte)34 : (byte)248;
        byte cg = passed ? (byte)197 : (byte)81;
        byte cb = passed ? (byte)94 : (byte)73;

        var lx = (int)Math.Round(left.SubPixelU);
        var ly = (int)Math.Round(left.SubPixelV);
        var rx = (int)Math.Round(right.SubPixelU);
        var ry = (int)Math.Round(right.SubPixelV);

        DrawCrosshair(lx, ly, 11, cr, cg, cb);
        DrawCrosshair(rx, ry, 11, cr, cg, cb);
        DrawLine(lx, ly, rx, ry, cr, cg, cb);

        if (defectPixels > 20)
        {
            var mx = (lx + rx) / 2;
            var my = (ly + ry) / 2;
            DrawRect(mx - 22, my - 22, mx + 22, my + 22, 248, 81, 73);
        }

        // Outer pass/fail status border
        DrawRect(1, 1, FrameWidth - 2, FrameHeight - 2, cr, cg, cb);
        return bmp;
    }
}

public sealed class VisionPipelineService
{
    private readonly Lock _sync = new();
    private readonly VisionCalibrationStore _calStore;
    private readonly string? _archiveRoot;
    private readonly List<VisionInspectionRecord> _history = [];
    private byte[] _latestBmpBytes = [];
    private int _seqCounter;

    public VisionCalibrationMatrix ActiveCalibration { get; private set; }
    public int TotalInspected { get; private set; }
    public int PassCount { get; private set; }
    public int NgCount { get; private set; }

    public VisionPipelineService(string equipmentId, string? storageRoot)
    {
        _calStore = new VisionCalibrationStore(storageRoot);
        ActiveCalibration = _calStore.LoadOrCreate(equipmentId);

        if (!string.IsNullOrWhiteSpace(storageRoot))
        {
            _archiveRoot = Path.Combine(storageRoot, "vision-archive");
            Directory.CreateDirectory(_archiveRoot);
        }

        // Capture an initial clean baseline frame on startup
        RunInspection(equipmentId, "StartupInit", toleranceMm: 0.150, shiftPxU: 1.8, shiftPxV: -1.2, angleDeg: 0.22, archiveAlways: false);
    }

    public void SwitchEquipment(string equipmentId)
    {
        lock (_sync)
        {
            ActiveCalibration = _calStore.LoadOrCreate(equipmentId);
            RunInspection(equipmentId, "TemplateSwitch", toleranceMm: 0.150, shiftPxU: 1.4, shiftPxV: -0.9, angleDeg: 0.15, archiveAlways: false);
        }
    }

    public VisionCalibrationMatrix Recalibrate(string equipmentId, IReadOnlyList<CalibrationPointPair> points)
    {
        lock (_sync)
        {
            var solved = VisionCalibrationMatrix.SolveFromPoints(equipmentId, points, FiducialVisionProcessor.RefCenterU, FiducialVisionProcessor.RefCenterV);
            ActiveCalibration = solved;
            _calStore.Save(solved);
            return solved;
        }
    }

    public VisionInspectionRecord RunInspection(
        string equipmentId,
        string triggerSource,
        double toleranceMm = 0.150,
        double? shiftPxU = null,
        double? shiftPxV = null,
        double? angleDeg = null,
        bool injectSurfaceDefect = false,
        bool occludeFiducial = false,
        bool archiveAlways = false)
    {
        lock (_sync)
        {
            var sw = Stopwatch.StartNew();
            var seq = ++_seqCounter;

            // Default sub-pixel die placement jitter if not explicitly specified
            var su = shiftPxU ?? Math.Sin(seq * 1.37) * 2.4;
            var sv = shiftPxV ?? Math.Cos(seq * 0.93) * 1.9;
            var ang = angleDeg ?? Math.Sin(seq * 0.71) * 0.45;

            var gray = FiducialVisionProcessor.RenderSyntheticDieFrame(
                su, sv, ang, injectSurfaceDefect, occludeFiducial, seed: 1000 + seq);

            var left = FiducialVisionProcessor.MatchFiducialSubPixel(
                gray, (int)FiducialVisionProcessor.RefLeftFiducialU, (int)FiducialVisionProcessor.RefLeftFiducialV);
            var right = FiducialVisionProcessor.MatchFiducialSubPixel(
                gray, (int)FiducialVisionProcessor.RefRightFiducialU, (int)FiducialVisionProcessor.RefRightFiducialV);

            var centerU = (left.SubPixelU + right.SubPixelU) * 0.5;
            var centerV = (left.SubPixelV + right.SubPixelV) * 0.5;
            var detectedAngleDeg = Math.Atan2(right.SubPixelV - left.SubPixelV, right.SubPixelU - left.SubPixelU) * (180.0 / Math.PI);

            var comp = ActiveCalibration.ComputeCompensation(
                centerU, centerV,
                FiducialVisionProcessor.RefCenterU, FiducialVisionProcessor.RefCenterV,
                detectedAngleDeg, 0.0);

            var defectPixels = FiducialVisionProcessor.CountSurfaceDefectPixels(gray, centerU, centerV);
            var edgeStrength = Math.Round((left.SobelContrast + right.SobelContrast) * 0.5, 2);

            string verdictCode = "OK_ALIGNED";
            string verdictDetail = $"Aligned (dX={comp.DxMm:+0.000;-0.000}mm, dY={comp.DyMm:+0.000;-0.000}mm, dT={comp.DThetaDeg:+0.00;-0.00}deg)";
            bool passed = true;

            if (!left.Found || !right.Found || Math.Min(left.ZnccScore, right.ZnccScore) < 0.68)
            {
                passed = false;
                verdictCode = "NG_FIDUCIAL_LOW_SCORE";
                verdictDetail = $"Fiducial pattern lost (ZNCC L={left.ZnccScore:F2}, R={right.ZnccScore:F2} < 0.68)";
            }
            else if (defectPixels > 22)
            {
                passed = false;
                verdictCode = "NG_SURFACE_DEFECT";
                verdictDetail = $"Die surface particle/chipping detected ({defectPixels} px > limit 22 px)";
            }
            else if (comp.EuclideanMm > toleranceMm)
            {
                passed = false;
                verdictCode = "NG_OFFSET_OUT_OF_TOL";
                verdictDetail = $"Placement offset {comp.EuclideanMm:F3}mm exceeds tolerance {toleranceMm:F3}mm";
            }

            var bmp = FiducialVisionProcessor.EncodeAnnotatedBmp(gray, left, right, passed, defectPixels);
            sw.Stop();

            _latestBmpBytes = bmp;
            TotalInspected++;
            if (passed) PassCount++;
            else NgCount++;

            string? archivedFile = null;
            if ((!passed || archiveAlways) && _archiveRoot is not null)
            {
                archivedFile = SaveToArchive(equipmentId, passed, verdictCode, seq, bmp);
            }

            var rec = new VisionInspectionRecord(
                $"VIS-{seq:D5}",
                DateTime.UtcNow,
                equipmentId,
                triggerSource,
                passed,
                verdictCode,
                verdictDetail,
                left.SubPixelU,
                left.SubPixelV,
                left.ZnccScore,
                right.SubPixelU,
                right.SubPixelV,
                right.ZnccScore,
                Math.Round(centerU, 3),
                Math.Round(centerV, 3),
                Math.Round(detectedAngleDeg, 3),
                comp.DxMm,
                comp.DyMm,
                comp.DThetaDeg,
                comp.EuclideanMm,
                toleranceMm,
                defectPixels,
                edgeStrength,
                Math.Round(sw.Elapsed.TotalMilliseconds, 2),
                archivedFile);

            _history.Add(rec);
            if (_history.Count > 80) _history.RemoveAt(0);

            if (archivedFile is not null && _archiveRoot is not null)
            {
                var sidecarPath = Path.Combine(GetEquipArchiveDir(equipmentId), Path.ChangeExtension(archivedFile, ".json"));
                File.WriteAllText(sidecarPath, JsonSerializer.Serialize(rec, EquipmentProject.JsonOptions));
            }

            return rec;
        }
    }

    public byte[] GetLatestBmpBytes()
    {
        lock (_sync) return _latestBmpBytes;
    }

    public VisionInspectionRecord? LatestRecord
    {
        get { lock (_sync) return _history.LastOrDefault(); }
    }

    public IReadOnlyList<VisionInspectionRecord> GetRecentRecords(int limit = 25)
    {
        lock (_sync) return _history.TakeLast(limit).Reverse().ToList();
    }

    public IReadOnlyList<VisionInspectionRecord> ListArchivedNgRecords(string equipmentId, int limit = 30)
    {
        lock (_sync)
        {
            if (_archiveRoot is null)
            {
                return _history.Where(r => !r.Passed || r.ArchivedBmpFileName is not null).TakeLast(limit).Reverse().ToList();
            }

            var dir = GetEquipArchiveDir(equipmentId);
            if (!Directory.Exists(dir)) return [];

            var list = new List<VisionInspectionRecord>();
            foreach (var jsonFile in Directory.GetFiles(dir, "*.json").OrderByDescending(f => f).Take(limit))
            {
                try
                {
                    var rec = JsonSerializer.Deserialize<VisionInspectionRecord>(File.ReadAllText(jsonFile), EquipmentProject.JsonOptions);
                    if (rec is not null) list.Add(rec);
                }
                catch
                {
                    // Skip malformed sidecars
                }
            }
            return list;
        }
    }

    public byte[]? ReadArchivedBmp(string equipmentId, string fileName)
    {
        if (_archiveRoot is null || string.IsNullOrWhiteSpace(fileName)) return null;
        var safeName = Path.GetFileName(fileName);
        var fullPath = Path.Combine(GetEquipArchiveDir(equipmentId), safeName);
        return File.Exists(fullPath) ? File.ReadAllBytes(fullPath) : null;
    }

    private string GetEquipArchiveDir(string equipmentId)
    {
        var safe = string.Concat(equipmentId.Where(c => char.IsLetterOrDigit(c) || c is '_' or '-'));
        var dir = Path.Combine(_archiveRoot!, safe);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private string SaveToArchive(string equipmentId, bool passed, string verdictCode, int seq, byte[] bmpBytes)
    {
        var dir = GetEquipArchiveDir(equipmentId);
        var tag = passed ? "OK" : "NG";
        var fileName = $"{DateTime.UtcNow:yyyyMMdd_HHmmss}_{tag}_{seq:D4}_{verdictCode}.bmp";
        File.WriteAllBytes(Path.Combine(dir, fileName), bmpBytes);

        // Bound disk archive size to 60 most recent frames
        var existingBmps = Directory.GetFiles(dir, "*.bmp").OrderByDescending(f => f).Skip(60).ToList();
        foreach (var oldBmp in existingBmps)
        {
            try
            {
                File.Delete(oldBmp);
                var oldJson = Path.ChangeExtension(oldBmp, ".json");
                if (File.Exists(oldJson)) File.Delete(oldJson);
            }
            catch { }
        }

        return fileName;
    }
}
