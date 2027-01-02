namespace Opti.Core.Profile;

/// <summary>Fixed local configuration hints, not an actual capture-state or performance receipt.</summary>
public sealed record GameDvrConfigurationObservation(int? GameDvr, int? AppCapture, int? HistoricalCapture)
{
    public bool IsComplete => GameDvr is 0 or 1 && AppCapture is 0 or 1 && HistoricalCapture is 0 or 1;
    public bool AllEnabled => GameDvr == 1 && AppCapture == 1 && HistoricalCapture == 1;
    public bool HistoricalOnlyDisabled => GameDvr == 1 && AppCapture == 1 && HistoricalCapture == 0;
}
