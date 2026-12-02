namespace PersonalPcAgent.Runtime;

/// <summary>
/// Fast local visual diff helper for silent Live Call background screen sampling.
/// Computes a 16x16 grayscale luma fingerprint from a raw BGRA buffer and detects meaningful visual changes
/// without running PNG encoding or calling a Vision LLM on static frames.
/// </summary>
public static class LiveFrameChangeDetector
{
    public const int GridSize = 16;
    public const int FingerprintLength = GridSize * GridSize;
    public const double DefaultChangeThreshold = 7.5;

    public static byte[] ComputeLumaFingerprintFromBgra(byte[] bgra, int width, int height)
    {
        if (bgra is null || width <= 0 || height <= 0 || bgra.Length < width * height * 4)
        {
            return [];
        }

        var fingerprint = new byte[FingerprintLength];
        for (var gy = 0; gy < GridSize; gy++)
        {
            var yStart = gy * height / GridSize;
            var yEnd = Math.Max(yStart + 1, (gy + 1) * height / GridSize);
            var yStep = Math.Max(1, (yEnd - yStart) / 4);

            for (var gx = 0; gx < GridSize; gx++)
            {
                var xStart = gx * width / GridSize;
                var xEnd = Math.Max(xStart + 1, (gx + 1) * width / GridSize);
                var xStep = Math.Max(1, (xEnd - xStart) / 4);

                long sum = 0;
                var samples = 0;
                for (var y = yStart; y < yEnd; y += yStep)
                {
                    var rowOffset = y * width;
                    for (var x = xStart; x < xEnd; x += xStep)
                    {
                        var idx = (rowOffset + x) * 4;
                        // ITU-R BT.601 integer approximation on BGRA bytes
                        var luma = (29 * bgra[idx] + 150 * bgra[idx + 1] + 77 * bgra[idx + 2]) >> 8;
                        sum += luma;
                        samples++;
                    }
                }

                fingerprint[gy * GridSize + gx] = samples > 0 ? (byte)(sum / samples) : (byte)0;
            }
        }

        return fingerprint;
    }

    public static double ComputeMeanAbsDiff(byte[] previous, byte[] current)
    {
        if (previous is null || current is null || previous.Length == 0 || previous.Length != current.Length)
        {
            return 255.0;
        }

        long diffSum = 0;
        for (var i = 0; i < current.Length; i++)
        {
            diffSum += Math.Abs(previous[i] - current[i]);
        }

        return diffSum / (double)current.Length;
    }

    public static bool HasMeaningfulChange(byte[]? previous, byte[] current, double threshold = DefaultChangeThreshold)
    {
        if (current is null || current.Length == 0)
        {
            return false;
        }

        if (previous is null || previous.Length != current.Length)
        {
            return true;
        }

        return ComputeMeanAbsDiff(previous, current) >= threshold;
    }
}
