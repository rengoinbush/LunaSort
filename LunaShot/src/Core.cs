using System.Numerics;

namespace LunaShot;

/// <summary>Pure calculations, kept apart from the game so they can be tested.</summary>
public static class Core
{
    public const int MaxSide = 16384; // Direct3D 11 texture limit

    /// <summary>Size with the same shape as the current picture, whose short side is <paramref name="shortSide"/>. Never smaller than the current size.</summary>
    public static (uint W, uint H) Target(uint w, uint h, int shortSide)
    {
        var s = (double)shortSide / Math.Min(w, h);
        return s <= 1 ? (w, h) : Scale(w, h, s);
    }

    public static (uint W, uint H) Scale(uint w, uint h, double s)
    {
        s = Math.Min(s, (double)MaxSide / Math.Max(w, h));
        return (Even(w * s), Even(h * s));
        static uint Even(double v) => (uint)Math.Round(v / 2) * 2;
    }

    public static double Mp(uint w, uint h) => (double)w * h / 1e6;

    /// <summary>Video memory (MB) expected after going from one size to another.</summary>
    public static double Predict(double usedMb, double mbPerMp, double fromMp, double toMp) => usedMb + (mbPerMp * (toMp - fromMp));

    /// <summary>
    /// Next size to go to. Unknown cost: a small step first. Goal more than about 4x what was measured: through 4K first,
    /// because the cost per megapixel drops with size (measured 31 Dec 2026: 462 MB at 1800p, 341 MB at 2160p).
    /// </summary>
    public static (uint W, uint H) NextStep(uint w, uint h, uint goalW, uint goalH, double measuredMp)
    {
        var goal = Mp(goalW, goalH);
        if (measuredMp <= 0)
        {
            var s = Scale(w, h, 1.25);
            return Mp(s.W, s.H) < goal ? s : (goalW, goalH);
        }

        var mid = Target(w, h, 2160);
        return goal > 4.1 * measuredMp && Mp(mid.W, mid.H) > measuredMp * 1.05 && Mp(mid.W, mid.H) < goal ? mid : (goalW, goalH);
    }

    /// <summary>Largest short side that stays under the limit.</summary>
    public static int LargestFit(uint w, uint h, double usedMb, double mbPerMp, double limitMb)
    {
        var mp = Mp(w, h);
        var room = mp + (Math.Max(0, limitMb - usedMb) / mbPerMp);
        return (int)(Math.Min(w, h) * Math.Sqrt(room / mp));
    }
}
