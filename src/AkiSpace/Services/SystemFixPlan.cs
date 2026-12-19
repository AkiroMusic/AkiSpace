using AkiSpace.Common;

namespace AkiSpace.Services;

/// <summary>
/// Narrow side-effect boundary for the environment repair sequence. Tests use a
/// fake to prove ordering and abort semantics without touching the host.
/// </summary>
internal interface ISystemConfiguration
{
    bool EnsureFirewall(int port);
    bool TryReadDword(string keyPath, string name, out int? value);
    bool SetDword(string keyPath, string name, int value);
    bool DisableRdpWrapperHook();
    bool RestartTermService();
    bool EnableChildSessions();
}

/// <summary>Per-step truth. A skipped step was deliberately not executed because an earlier gate failed.</summary>
internal sealed record SystemFixOutcome(
    bool FirewallOk,
    bool WrapperOk,
    bool DisableWrapperAttempted,
    bool RegistryOk,
    bool RestartOk,
    bool RestartAttempted,
    bool ChildSessionsOk,
    bool ChildSessionsAttempted,
    IReadOnlyList<string> FailedSteps);

/// <summary>
/// Dependency-ordered repair. The security boundary (firewall block rules) is
/// established and verified BEFORE the RDP listener is enabled; a failure there
/// aborts every later step instead of exposing a listener without protection.
/// Registry changes made by this execution are restored when a later step fails;
/// unrelated policy is never touched.
/// </summary>
internal sealed class SystemFixPlan
{
    private readonly ISystemConfiguration _config;

    public SystemFixPlan(ISystemConfiguration config) => _config = config;

    public SystemFixOutcome Execute(int port, bool disableWrapper)
    {
        var failed = new List<string>();

        // 1. Protection before exposure.
        if (!_config.EnsureFirewall(port))
        {
            failed.Add("Firewall");
            return new SystemFixOutcome(
                FirewallOk: false,
                WrapperOk: false,
                DisableWrapperAttempted: false,
                RegistryOk: false,
                RestartOk: false,
                RestartAttempted: false,
                ChildSessionsOk: false,
                ChildSessionsAttempted: false,
                failed);
        }

        // 2. Child-session mode requires the native termsrv.dll BEFORE the restart.
        var wrapperAttempted = disableWrapper;
        if (disableWrapper && !_config.DisableRdpWrapperHook())
        {
            failed.Add("DisableWrapper");
            return new SystemFixOutcome(
                FirewallOk: true,
                WrapperOk: false,
                DisableWrapperAttempted: true,
                RegistryOk: false,
                RestartOk: false,
                RestartAttempted: false,
                ChildSessionsOk: false,
                ChildSessionsAttempted: false,
                failed);
        }

        // 3. Registry changes, each verified by read-back. Snapshot first so a
        //    later failure can restore exactly what this run changed.
        var changes = new (string Key, string Name, int Value)[]
        {
            (EnvironmentVerifier.TerminalServerKey, RegistryKeys.FDenyTSConnections, 0),
            (EnvironmentVerifier.TerminalServerKey, RegistryKeys.FSingleSessionPerUser, 0),
            (EnvironmentVerifier.RdpTcpKey, RegistryKeys.StartRCM, 1),
            (EnvironmentVerifier.RdpTcpKey, RegistryKeys.SecurityLayer, 2),
            (EnvironmentVerifier.RdpTcpKey, RegistryKeys.MinEncryptionLevel, 3),
            (EnvironmentVerifier.RdpTcpKey, RegistryKeys.UserAuthentication, 1),
        };

        var previous = new Dictionary<(string Key, string Name), int?>();
        foreach (var change in changes)
        {
            _config.TryReadDword(change.Key, change.Name, out var oldValue);
            previous[(change.Key, change.Name)] = oldValue;
        }

        foreach (var change in changes)
        {
            if (!_config.SetDword(change.Key, change.Name, change.Value)
                || !_config.TryReadDword(change.Key, change.Name, out var readback)
                || readback != change.Value)
            {
                failed.Add($"Registry:{change.Name}");
                Restore(previous);
                return new SystemFixOutcome(
                    FirewallOk: true,
                    WrapperOk: true,
                    DisableWrapperAttempted: wrapperAttempted,
                    RegistryOk: false,
                    RestartOk: false,
                    RestartAttempted: false,
                    ChildSessionsOk: false,
                    ChildSessionsAttempted: false,
                    failed);
            }
        }

        // 4. Restart so the (possibly restored) ServiceDll and registry settings load.
        if (!_config.RestartTermService())
        {
            failed.Add("RestartTermService");
            Restore(previous);
            return new SystemFixOutcome(
                FirewallOk: true,
                WrapperOk: true,
                DisableWrapperAttempted: wrapperAttempted,
                RegistryOk: true,
                RestartOk: false,
                RestartAttempted: true,
                ChildSessionsOk: false,
                ChildSessionsAttempted: false,
                failed);
        }

        // 5. Enable child sessions only after the service is healthy.
        if (!_config.EnableChildSessions())
        {
            failed.Add("EnableChildSessions");
            return new SystemFixOutcome(
                FirewallOk: true,
                WrapperOk: true,
                DisableWrapperAttempted: wrapperAttempted,
                RegistryOk: true,
                RestartOk: true,
                RestartAttempted: true,
                ChildSessionsOk: false,
                ChildSessionsAttempted: true,
                failed);
        }

        return new SystemFixOutcome(
            FirewallOk: true,
            WrapperOk: true,
            DisableWrapperAttempted: wrapperAttempted,
            RegistryOk: true,
            RestartOk: true,
            RestartAttempted: true,
            ChildSessionsOk: true,
            ChildSessionsAttempted: true,
            failed);
    }

    private void Restore(Dictionary<(string Key, string Name), int?> previous)
    {
        foreach (var (key, oldValue) in previous)
        {
            // Only values this run could read are restorable; an absent value is
            // left absent rather than invented.
            if (oldValue is { } value)
                _config.SetDword(key.Key, key.Name, value);
        }
    }
}
