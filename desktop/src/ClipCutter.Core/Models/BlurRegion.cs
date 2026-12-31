namespace ClipCutter.Core.Models;

/// <summary>Half-open source time interval, normalized coordinates in the upright source frame.</summary>
public sealed record BlurRegion(
    double StartSec, double EndSec,
    double X = 0, double Y = 0, double Width = 1, double Height = 1,
    int Strength = 36, bool Opaque = false)
{
    public bool IsFullFrame => X == 0 && Y == 0 && Width == 1 && Height == 1;

    public void Validate()
    {
        if (!(StartSec >= 0 && EndSec > StartSec && double.IsFinite(EndSec) &&
              X >= 0 && Y >= 0 && Width > 0 && Height > 0 &&
              X + Width <= 1.0000001 && Y + Height <= 1.0000001 && Strength is >= 1 and <= 100))
            throw new ArgumentException("Проверьте время, границы и силу размытия.");
    }
}
