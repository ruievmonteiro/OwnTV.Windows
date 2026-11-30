namespace OwnTV.Core.Ports;

/// <summary>Rollout surface of a shipped phase. F0/F1 remain baseline and cannot be switched off.</summary>
public enum RolloutFeature
{
    F2,
    F3,
    F4A,
    F5,
    F6,
    F7,
}

/// <summary>
/// Local, additive feature flags. They hide feature surfaces and suppress Sports background work;
/// stored data, Core blocks, payload 21, backup v28 and migrations are never changed.
/// </summary>
public static class FeatureFlags
{
    public static IReadOnlyList<RolloutFeature> All { get; } = Enum.GetValues<RolloutFeature>();

    public static string Key(RolloutFeature feature) => "feature." + feature switch
    {
        RolloutFeature.F2 => "f2",
        RolloutFeature.F3 => "f3",
        RolloutFeature.F4A => "f4a",
        RolloutFeature.F5 => "f5",
        RolloutFeature.F6 => "f6",
        RolloutFeature.F7 => "f7",
        _ => throw new ArgumentOutOfRangeException(nameof(feature)),
    };

    public static bool IsEnabled(GeneralSettings settings, RolloutFeature feature) =>
        settings.GetBool(Key(feature));
}
