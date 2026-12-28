namespace Opti.AntiStutterCapture.Experimental;

/// <summary>Read-only build identity for the opt-in embedded engineering build. Carries no native capability.</summary>
public static class ExperimentalCaptureBuild
{
    public static bool OwnedControlCodeIncluded => true;
    // Including managed code in one application's dependency graph is not permission or validation.
    public static bool NativeCaptureAvailable => false;
}
