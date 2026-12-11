using System;
using System.IO;
using MCPForUnity.Editor.Constants;
using MCPForUnity.Editor.Helpers;
using MCPForUnity.Editor.Windows;
using UnityEditor;
using UnityEngine;

namespace MCPForUnity.Editor.Services
{
    /// <summary>
    /// Watches for external MCP session-start triggers on a running Editor:
    /// 1. A trigger file in ~/.unity-mcp (CLI: "unity-mcp instance connect") — equivalent
    ///    to clicking Connect / Start Session in the MCP window. The file may optionally
    ///    contain a project name or project-hash prefix to target one instance; an empty
    ///    file triggers the first disconnected instance that sees it.
    /// 2. "Auto-Connect When Server Starts" in Advanced Settings (HTTP Local): connects
    ///    whenever the local server is reachable but no session is running, so a session
    ///    dropped while the server stayed up heals itself. A manual End Session is respected
    ///    (<see cref="ManualSessionEndKey"/>) until the user starts a session again or the
    ///    server comes back up after being unreachable (3 consecutive failed probes, then a
    ///    reachable one). Skipped while compiling/importing, while a reload-resume
    ///    (<see cref="HttpBridgeReloadHandler"/>) or an interrupted auto-start reconnect
    ///    (<see cref="HttpAutoStartHandler"/>) still owns bridge revival, and for a back-off
    ///    after a failed start that doubles per failure (15 s up to 5 min) unless the server
    ///    restarts meanwhile. The setting is per project. Racing another start is safe:
    ///    TransportManager coalesces concurrent StartAsync calls per mode.
    /// </summary>
    [InitializeOnLoad]
    internal static class ConnectTriggerWatcher
    {
        private const double PollIntervalSeconds = 1.0;
        // Generous: the editor does not poll while it compiles or reloads, and a trigger
        // written meanwhile must still count once it is back.
        private const double TriggerMaxAgeSeconds = 120.0;
        private const double ReachabilityPollIntervalSeconds = 3.0;
        private const double FailedStartBackoffSeconds = 15.0;
        private const double MaxFailedStartBackoffSeconds = 300.0;
        // A single connect probe can fail under thread-pool starvation; only this many in a row mark
        // the server as down (so the next reachable probe counts as a restart).
        private const int UnreachableProbesForServerDown = 3;
        private const string ServerWasReachableKey = "ConnectTriggerWatcher.ServerWasReachable";

        /// <summary>
        /// SessionState flag: the user ended the session from the MCP window. Survives domain
        /// reloads, not editor restarts. Set by McpConnectionSection, cleared when a session is
        /// started deliberately (window toggle, Start Server, connect trigger) or the server
        /// comes back up (rising edge).
        /// </summary>
        internal const string ManualSessionEndKey = "ConnectTriggerWatcher.ManualSessionEnd";

        private static double lastReachabilityPollTime;
        private static double autoConnectNotBefore;
        private static int consecutiveFailedStarts;
        private static int consecutiveUnreachableProbes;
        // In flight on the thread pool; read on a later tick so the editor never waits on it.
        private static System.Threading.Tasks.Task<bool> reachabilityProbe;

        private static readonly string TriggerPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".unity-mcp",
            "connect.trigger");

        private static double lastPollTime;
        private static bool connectInProgress;

        static ConnectTriggerWatcher()
        {
            if (Application.isBatchMode &&
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("UNITY_MCP_ALLOW_BATCH")))
            {
                return;
            }
            EditorApplication.update += Poll;
        }

        private static void Poll()
        {
            double now = EditorApplication.timeSinceStartup;
            if (connectInProgress || now - lastPollTime < PollIntervalSeconds)
            {
                return;
            }
            lastPollTime = now;

            PollAutoConnect(now);
            if (connectInProgress || HttpBridgeReloadHandler.IsEditorBusy())
            {
                return;
            }

            try
            {
                if (!File.Exists(TriggerPath))
                {
                    return;
                }

                double ageSeconds = (DateTime.UtcNow - File.GetLastWriteTimeUtc(TriggerPath)).TotalSeconds;
                if (ageSeconds > TriggerMaxAgeSeconds)
                {
                    File.Delete(TriggerPath);
                    return;
                }

                string target = File.ReadAllText(TriggerPath).Trim();
                if (!string.IsNullOrEmpty(target) && !MatchesThisProject(target))
                {
                    return;
                }

                if (MCPServiceLocator.Bridge.IsRunning)
                {
                    // Already connected: consume only if explicitly targeted at this project,
                    // otherwise leave the trigger for a not-yet-connected instance.
                    if (!string.IsNullOrEmpty(target))
                    {
                        File.Delete(TriggerPath);
                    }
                    return;
                }

                File.Delete(TriggerPath);
                SessionState.EraseBool(ManualSessionEndKey);
                // Same as clicking Connect: take over bridge lifecycle so a pending reload-resume
                // or interrupted auto-start reconnect cannot bounce the session we establish.
                HttpBridgeReloadHandler.CancelPendingResume();
                HttpAutoStartHandler.CancelPendingReconnect();
                connectInProgress = true;
                McpLog.Info("Connect trigger received; starting MCP session.");
                _ = StartSessionAsync();
            }
            catch (Exception ex)
            {
                McpLog.Debug($"Connect trigger poll failed: {ex.Message}");
            }
        }

        private static void PollAutoConnect(double now)
        {
            if (reachabilityProbe == null && now - lastReachabilityPollTime < ReachabilityPollIntervalSeconds)
            {
                return;
            }

            try
            {
                if (!AutoConnectEnabled
                    || !EditorConfigurationCache.Instance.UseHttpTransport
                    || HttpEndpointUtility.IsRemoteScope())
                {
                    reachabilityProbe = null;
                    return;
                }

                // Checked before probing so a server (re)start during the skip is still seen
                // as a rising edge afterwards. A pending reload-resume or auto-start reconnect
                // owns bridge revival; never race it.
                if (HttpBridgeReloadHandler.IsEditorBusy()
                    || HttpBridgeReloadHandler.IsResumePending
                    || SessionState.GetBool(HttpAutoStartHandler.ConnectPendingKey, false))
                {
                    reachabilityProbe = null;
                    return;
                }

                // Already connected: nothing to heal. A running HTTP Local session implies the server
                // is up, so record it as reachable: a later manual End Session must not look
                // like a server (re)start (rising edge) on the next probe.
                if (MCPServiceLocator.Bridge.IsRunning)
                {
                    reachabilityProbe = null;
                    consecutiveUnreachableProbes = 0;
                    SessionState.SetBool(ServerWasReachableKey, true);
                    return;
                }

                // The connect attempt runs on the pool: on Windows a refused loopback connect takes
                // ~2 s, so probing on the main thread stalled the editor every interval while the
                // server was down.
                if (reachabilityProbe == null)
                {
                    lastReachabilityPollTime = now;
                    reachabilityProbe = MCPServiceLocator.Server.IsLocalHttpServerReachableAsync();
                    return;
                }
                if (!reachabilityProbe.IsCompleted)
                {
                    return;
                }
                bool reachable = reachabilityProbe.Status == System.Threading.Tasks.TaskStatus.RanToCompletion
                    && reachabilityProbe.Result;
                reachabilityProbe = null;
                bool wasReachable = SessionState.GetBool(ServerWasReachableKey, false);
                if (reachable)
                {
                    consecutiveUnreachableProbes = 0;
                    SessionState.SetBool(ServerWasReachableKey, true);
                }
                else if (++consecutiveUnreachableProbes >= UnreachableProbesForServerDown)
                {
                    SessionState.SetBool(ServerWasReachableKey, false);
                }

                if (!reachable)
                {
                    return;
                }

                // A manual End Session is overridden only by the server (re)starting
                // (unreachable -> reachable); otherwise heal any dropped session.
                bool risingEdge = !wasReachable;
                if (risingEdge)
                {
                    SessionState.EraseBool(ManualSessionEndKey);
                    // A restarted server deserves a prompt attempt, whatever failed before.
                    consecutiveFailedStarts = 0;
                    autoConnectNotBefore = 0;
                }
                else if (SessionState.GetBool(ManualSessionEndKey, false) || now < autoConnectNotBefore)
                {
                    return;
                }

                connectInProgress = true;
                McpLog.Info(risingEdge
                    ? "Local MCP server became reachable; auto-connecting session."
                    : "Local MCP server reachable but no session running; auto-connecting session.");
                _ = StartSessionAsync();
            }
            catch (Exception ex)
            {
                McpLog.Debug($"Auto-connect poll failed: {ex.Message}");
            }
        }

        private static async System.Threading.Tasks.Task StartSessionAsync()
        {
            try
            {
                bool started = await MCPServiceLocator.Bridge.StartAsync();
                if (started)
                {
                    consecutiveFailedStarts = 0;
                    McpLog.Info("Session connected (external trigger).");
                    MCPForUnityEditorWindow.RequestHealthVerification();
                }
                else
                {
                    OnStartFailed("failed to start MCP session.");
                }
            }
            catch (Exception ex)
            {
                OnStartFailed($"session start failed: {ex.Message}");
            }
            finally
            {
                connectInProgress = false;
            }
        }

        // Doubles the back-off per failure; only the first failure in a row is a warning, so a
        // port held by something that is not an MCP server does not flood the console.
        private static void OnStartFailed(string reason)
        {
            consecutiveFailedStarts++;
            double backoff = Math.Min(
                FailedStartBackoffSeconds * Math.Pow(2, consecutiveFailedStarts - 1),
                MaxFailedStartBackoffSeconds);
            autoConnectNotBefore = EditorApplication.timeSinceStartup + backoff;
            string message = $"MCP session start: {reason} Next auto-connect attempt in {backoff:0}s.";
            if (consecutiveFailedStarts == 1) McpLog.Warn(message);
            else McpLog.Debug(message);
        }

        /// <summary>
        /// "Auto-Connect When Server Starts", stored per project. Falls back to the former
        /// machine-wide value until this project writes its own.
        /// </summary>
        internal static bool AutoConnectEnabled
        {
            get
            {
                string projectKey = ProjectIdentityUtility.GetProjectScopedKey(EditorPrefKeys.AutoConnectOnServerStart);
                return EditorPrefs.HasKey(projectKey)
                    ? EditorPrefs.GetBool(projectKey, false)
                    : EditorPrefs.GetBool(EditorPrefKeys.AutoConnectOnServerStart, false);
            }
            set => EditorPrefs.SetBool(ProjectIdentityUtility.GetProjectScopedKey(EditorPrefKeys.AutoConnectOnServerStart), value);
        }

        /// <summary>
        /// Accepts what "unity-mcp instance list" prints: the project name, a prefix (4+ chars)
        /// of the project hash, or "Name@hash".
        /// </summary>
        internal static bool MatchesThisProject(string target)
        {
            return MatchesProject(target, ProjectIdentityUtility.GetProjectName(), ProjectIdentityUtility.GetProjectHash());
        }

        internal static bool MatchesProject(string target, string projectName, string projectHash)
        {
            bool NameMatches(string n) => string.Equals(n, projectName, StringComparison.OrdinalIgnoreCase);
            bool HashMatches(string h) => h.Length >= 4 && projectHash.StartsWith(h, StringComparison.OrdinalIgnoreCase);

            int at = target.LastIndexOf('@');
            if (at >= 0)
            {
                return NameMatches(target.Substring(0, at)) && HashMatches(target.Substring(at + 1));
            }
            return NameMatches(target) || HashMatches(target);
        }
    }
}
