namespace OwnTV.Desktop.App.Theming;

/// <summary>Animation level shared with OwnTV_Mobile (`AnimationLevel`).</summary>
public enum AnimationLevel
{
    FULL,
    OFF,
}

/// <summary>
/// Motion parameters matching OwnTV_Mobile `MobileMotion`.
/// Compose uses springs; WPF can use duration/easing or snap when <see cref="AnimationLevel.OFF"/>.
/// </summary>
public sealed class MobileMotion
{
    public MobileMotion(AnimationLevel level) => Level = level;

    public AnimationLevel Level { get; }

    public bool Off => Level == AnimationLevel.OFF;

    /// Spatial: position/size changes. Compose `spring(0.85f, 380f)`; slight bounce.
    public double SpatialDampingRatio => 0.85;

    public double SpatialStiffness => 380.0;

    /// Fast/effects: press, chip, colour. Compose `spring(DampingRatioNoBouncy=1.0, 900f)`.
    public double FastDampingRatio => 1.0;

    public double FastStiffness => 900.0;

    /// When animations are off every spec snaps; duration 0 in WPF.
    public System.TimeSpan Duration => Off ? System.TimeSpan.Zero : System.TimeSpan.FromMilliseconds(160);
}
