namespace Porchlight.Addressing;

/// <summary>When listening ends and how long optional turns wait. A singleton so tests can change it.</summary>
public sealed class EngagementSettings
{
    public static readonly TimeSpan DefaultIdle = TimeSpan.FromMinutes(60);
    public const int DefaultDriftMessages = 15;
    public static readonly TimeSpan DefaultDebounce = TimeSpan.FromSeconds(3);

    public TimeSpan Idle { get; set; } = DefaultIdle;
    public int DriftMessages { get; set; } = DefaultDriftMessages;
    public TimeSpan Debounce { get; set; } = DefaultDebounce;
}
