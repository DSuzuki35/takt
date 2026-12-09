namespace TAKT.App.UI;

/// <summary>Decides whether the visible workspace needs real-time scope samples.</summary>
public static class ScopeCapturePolicy
{
    /// <summary>Returns true only while a scope-bearing page is visible.</summary>
    public static bool IsNeeded(bool uiVisible, AppPage page) =>
        uiVisible && (page == AppPage.Overview || page == AppPage.ChannelsAndDynamics);
}
