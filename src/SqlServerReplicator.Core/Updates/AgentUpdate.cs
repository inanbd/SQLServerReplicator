namespace SqlServerReplicator.Core.Updates;

/// <summary>
/// When the Sync Agent on this computer is updated along with the app. The app's new version brings the new agent;
/// putting it in place changes a Windows service, so Windows asks for permission once.
/// </summary>
public static class AgentUpdate
{
    public static bool IsNewer(string? candidate, string? installed) =>
        Version.TryParse(candidate, out var a) && Version.TryParse(installed, out var b) && a > b;

    /// <summary>
    /// Whether the agent that came with the app should take the installed one's place: it's newer, or the two can't talk
    /// to each other. Never when the installed one is newer (another copy of the app brought it): that would go back.
    /// </summary>
    /// <param name="bundled">The version that came with the app; null when it came without.</param>
    /// <param name="installed">The version on this computer; null when it can't be told.</param>
    public static bool IsNeeded(string? bundled, string? installed, bool speaksAnotherProtocol) =>
        bundled is not null && (IsNewer(bundled, installed) || (speaksAnotherProtocol && !IsNewer(installed, bundled)));

    /// <summary>
    /// Whether the app starts the update without being asked. Once per version: whoever refuses Windows' question isn't
    /// asked again at every start, and finds "Finish update" in Settings.
    /// </summary>
    /// <param name="appUpdatesItself">Installed with Setup.exe or as the portable copy. A build folder leaves the computer's service alone.</param>
    /// <param name="agentRuns">The service is up. A stopped one stays stopped, and is updated when it's started.</param>
    /// <param name="newerAppReady">A newer version of the app waits for a restart; the agent is updated after that one.</param>
    /// <param name="askedFor">The version Windows' question was last asked for.</param>
    public static bool StartsByItself(string? bundled, string? installed, bool appUpdatesItself, bool agentRuns, bool newerAppReady, string? askedFor) =>
        appUpdatesItself && agentRuns && !newerAppReady && IsNewer(bundled, installed) && askedFor != bundled;
}
