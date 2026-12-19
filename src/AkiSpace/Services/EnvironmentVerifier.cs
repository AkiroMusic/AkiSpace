using System.Diagnostics;
using System.Globalization;
using AkiSpace.Common;
using AkiSpace.Native;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace AkiSpace.Services;

/// <summary>
/// Result of one environment check. <paramref name="Id"/> is a stable machine-readable
/// identifier (never localized) used by callers for logic; Name/Detail are display
/// strings resolved through <see cref="Loc"/> at check time.
/// </summary>
public sealed record EnvCheckResult(string Id, string Name, bool Pass, string Detail);

/// <summary>
/// One-click environment setup & verification for the desktop-clone feature:
/// RDP enabled, multi-session allowed, RDP Wrapper present (Home edition),
/// StartRCM (Home fix), security hardening, firewall loopback rule, child
/// sessions enabled, RDP listener active.
/// </summary>
public sealed class EnvironmentVerifier
{
    private readonly ILogger<EnvironmentVerifier> _logger;
    private readonly ChildSessionManager _sessionManager;
    private readonly SettingsService _settingsService;

    // Static logger handle for the few static helpers (ReadDword/SetDword/FirewallRuleExists).
    // Defaults to NullLogger; the first instance constructed sets the shared sink.
    private static ILogger _sharedLogger = Microsoft.Extensions.Logging.Abstractions.NullLogger<EnvironmentVerifier>.Instance;

    public EnvironmentVerifier(ILogger<EnvironmentVerifier> logger, ChildSessionManager sessionManager, SettingsService settingsService)
    {
        _logger = logger;
        _sessionManager = sessionManager;
        _settingsService = settingsService;
        _sharedLogger = logger;  // last-constructed wins; sufficient for this single-instance service
    }

    private static void LogWarning(string message) => _sharedLogger.LogWarning(message);
    private static void LogWarning(Exception ex, string message) => _sharedLogger.LogWarning(ex, message);
    private static void LogError(Exception ex, string message) => _sharedLogger.LogError(ex, message);

    // ---- Registry paths (now in Common/RegistryKeys.cs) ----

    internal const string TerminalServerKey = RegistryKeys.TerminalServer;
    internal const string RdpTcpKey = RegistryKeys.RdpTcp;
    private const string TermServiceParamsKey = RegistryKeys.TermServiceParameters;

    // ---- Checks ----

    public List<EnvCheckResult> RunAllChecks(CancellationToken ct = default)
    {
        var results = new List<EnvCheckResult>();
        void Add(Func<EnvCheckResult> check)
        {
            ct.ThrowIfCancellationRequested();
            results.Add(check());
        }

        Add(CheckWindowsEdition);
        Add(CheckRdpEnabled);
        Add(CheckMultiSession);
        Add(CheckRdpWrapper);
        Add(CheckStartRcm);
        Add(CheckTermServiceRunning);
        Add(CheckFirewallLoopbackRule);
        Add(CheckChildSessions);
        Add(CheckRdpListener);
        Add(CheckTermsrvVersion);
        Add(CheckRdpWrapperHook);
        return results;
    }

    /// <summary>
    /// Async variant for UI callers: runs ALL checks on a worker thread and returns
    /// the fully populated list. Everything here is thread-safe (registry reads,
    /// ServiceController, firewall rule query, WTS queries, TCP probe) — but the
    /// listener probe alone blocks ~5s when the listener is down, so the batch must
    /// never run on the UI thread.
    /// </summary>
    public async Task<List<EnvCheckResult>> RunAllChecksAsync(CancellationToken ct = default)
    {
        return await Task.Run(() => RunAllChecks(ct), ct).ConfigureAwait(false);
    }

    // Listener probe is delegated to ChildSessionManager.

    /// <summary>Informational (always Pass): which Windows edition this is, since it
    /// decides whether standard RDP needs an unlock layer.</summary>
    public EnvCheckResult CheckWindowsEdition()
    {
        var edition = RdpWrapperInstaller.GetEditionId();
        var home = RdpWrapperInstaller.IsHomeEdition(edition);
        var detail = edition is null
            ? Loc.T("Chk_EditionUnknown")
            : Loc.F(home ? "Chk_EditionHome" : "Chk_EditionStandard", edition);
        return new("Edition", Loc.T("Chk_Edition"), true, detail);
    }

    public EnvCheckResult CheckRdpEnabled()
    {
        var value = ReadDword(TerminalServerKey, RegistryKeys.FDenyTSConnections);
        var pass = value == 0;
        return new("RdpEnabled", Loc.T("Chk_RdpEnabled"), pass,
            pass ? "fDenyTSConnections = 0" : Loc.F("Chk_RdpEnabledBad", value));
    }

    public EnvCheckResult CheckMultiSession()
    {
        var value = ReadDword(TerminalServerKey, RegistryKeys.FSingleSessionPerUser);
        var pass = value == 0;
        return new("MultiSession", Loc.T("Chk_MultiSession"), pass,
            pass ? "fSingleSessionPerUser = 0" : Loc.F("Chk_MultiSessionBad", value));
    }

    public EnvCheckResult CheckRdpWrapper()
    {
        var installed = _sessionManager.IsRdpWrapperInstalled();
        // On non-Home editions the unlock layer is NOT required (standard RDP is native),
        // so its absence must not read as a failure; on Home it genuinely gates standard RDP.
        var home = RdpWrapperInstaller.IsHomeEdition(RdpWrapperInstaller.GetEditionId());
        var pass = installed || !home;
        var detail = installed
            ? Loc.T("Chk_WrapperFound")
            : home ? Loc.T("Chk_WrapperMissing") : Loc.T("Chk_WrapperNotNeeded");
        return new("WrapperUnlock", Loc.T("Chk_WrapperUnlock"), pass, detail);
    }

    public EnvCheckResult CheckStartRcm()
    {
        var value = ReadDword(RdpTcpKey, RegistryKeys.StartRCM);
        var pass = value == 1;
        return new("StartRcm", Loc.T("Chk_StartRcm"), pass,
            pass ? "StartRCM = 1" : Loc.F("Chk_StartRcmBad", value));
    }

    public EnvCheckResult CheckTermServiceRunning()
    {
        try
        {
            using var sc = new System.ServiceProcess.ServiceController("TermService");
            var running = sc.Status == System.ServiceProcess.ServiceControllerStatus.Running;
            return new("TermService", Loc.T("Chk_TermService"), running,
                running ? Loc.T("Chk_TermRunning") : Loc.F("Chk_TermStatus", sc.Status));
        }
        catch (Exception ex)
        {
            return new("TermService", Loc.T("Chk_TermService"), false, Loc.F("Env_CheckFailed", ex.Message));
        }
    }

    public EnvCheckResult CheckFirewallLoopbackRule()
    {
        // The one-click fix installs two APP-OWNED inbound block rules (TCP + UDP)
        // on the RDP port with remoteip=any. Windows Firewall never inspects
        // loopback traffic, so loopback RDP keeps working while real remote clients
        // are blocked. The app does not delete or depend on Windows' built-in rules:
        // those names are localized and block rules already take precedence.
        var port = _sessionManager.GetConfiguredRdpPort();
        var tcp = GetFirewallRuleState("AkiSpace RDP Loopback", port, FirewallConstants.ProtocolTcp);
        var udp = GetFirewallRuleState("AkiSpace RDP Loopback (UDP)", port, FirewallConstants.ProtocolUdp);
        var profilesEnabled = AreAllFirewallProfilesEnabled();
        var allOk = tcp == FirewallRuleState.Correct
                    && udp == FirewallRuleState.Correct
                    && profilesEnabled == true;
        var detail = allOk
            ? Loc.T("Chk_FirewallOk")
            : Loc.F("Chk_FirewallBad", $"{tcp}/{udp}", profilesEnabled?.ToString() ?? "unknown");
        return new("FirewallLoopback", Loc.T("Chk_Firewall"), allOk, detail);
    }

    public EnvCheckResult CheckChildSessions()
    {
        var enabled = _sessionManager.IsChildSessionsEnabled();
        var id = _sessionManager.TryGetChildSessionId();
        var detail = enabled
            ? (id.HasValue ? Loc.F("Chk_ChildEnabledActive", id.Value) : Loc.T("Chk_ChildEnabledIdle"))
            : Loc.T("Chk_ChildDisabled");
        return new("ChildSessions", Loc.T("Chk_ChildSessions"), enabled, detail);
    }

    public EnvCheckResult CheckRdpListener()
    {
        var active = _sessionManager.IsRdpListenerActive();
        return new("Listener", Loc.T("Chk_Listener"), active,
            active ? Loc.F("Chk_ListenerOk", _sessionManager.GetConfiguredRdpPort()) : Loc.T("Chk_ListenerBad"));
    }

    public EnvCheckResult CheckTermsrvVersion()
    {
        var version = _sessionManager.GetTermsrvVersion();
        return new("TermsrvVersion", Loc.T("Chk_TermsrvVersion"), version != "unknown", version);
    }

    // ---- Fixes ----

    /// <summary>Applies the environment repair in dependency order. Requires admin.</summary>
    public List<EnvCheckResult> ApplyAllFixes(bool alsoDisableRdpWrapper = false)
    {
        // Disable the Wrapper hook ONLY for child-session mode or an explicit
        // override; standard-RDP-on-Home users need TermWrap to stay installed.
        var shouldDisableWrapper = alsoDisableRdpWrapper
            || _settingsService.Current.ConnectionMode == ConnectionMode.ChildSession;

        var outcome = new SystemFixPlan(new SystemConfigurationAdapter(this))
            .Execute(_sessionManager.GetConfiguredRdpPort(), shouldDisableWrapper);

        var results = new List<EnvCheckResult>();

        if (shouldDisableWrapper)
        {
            results.Add(new("FixDisableWrapper", Loc.T("Fx_DisableWrapper"), outcome.WrapperOk,
                outcome.WrapperOk
                    ? "TermService ServiceDll -> %SystemRoot%\\System32\\termsrv.dll"
                    : Loc.T("Fx_DisableWrapperFail")));
        }
        else
        {
            results.Add(new("FixKeepWrapper", Loc.T("Fx_KeepWrapper"), true,
                Loc.T("Fx_KeepWrapperDetail")));
        }

        results.Add(new("FixFirewall", Loc.T("Fx_Firewall"), outcome.FirewallOk,
            outcome.FirewallOk ? Loc.T("Fx_FirewallOk") : Loc.T("Fx_FirewallFail")));

        // Exposure gate: never enable/restart the listener when the app-owned
        // protection could not be established and verified.
        if (!outcome.FirewallOk)
        {
            results.Add(new("FixRestartTermService", Loc.T("Fx_RestartTermService"), false,
                Loc.T("Fx_SkippedFirewall")));
            results.Add(new("FixEnableChildSessions", Loc.T("Fx_EnableChildSessions"), false,
                Loc.T("Fx_SkippedFirewall")));
            results.Add(CheckRdpWrapperHook());
            return results;
        }

        // Read-back checks reflect the real machine state after the verified writes.
        results.Add(CheckRdpEnabled());
        results.Add(CheckMultiSession());
        results.Add(CheckStartRcm());

        results.Add(new("FixSecurity", Loc.T("Fx_Security"), outcome.RegistryOk,
            outcome.RegistryOk
                ? "SecurityLayer=2, MinEncryptionLevel=3, UserAuthentication=1 (verified)"
                : Loc.T("Fx_RegistryFail")));

        results.Add(new("FixRestartTermService", Loc.T("Fx_RestartTermService"), outcome.RestartOk,
            outcome.RestartOk
                ? Loc.T("Fx_RestartOk")
                : outcome.RestartAttempted ? Loc.T("Fx_RestartFail") : Loc.T("Fx_SkippedRestart")));

        results.Add(new("FixEnableChildSessions", Loc.T("Fx_EnableChildSessions"), outcome.ChildSessionsOk,
            outcome.ChildSessionsOk
                ? Loc.T("Fx_EnableChildOk")
                : outcome.ChildSessionsAttempted ? Loc.T("Fx_EnableChildFail") : Loc.T("Fx_SkippedChild")));

        results.Add(CheckRdpWrapperHook());
        return results;
    }

    /// <summary>Adapter that keeps host side effects behind the testable plan boundary.</summary>
    private sealed class SystemConfigurationAdapter : ISystemConfiguration
    {
        private readonly EnvironmentVerifier _owner;
        public SystemConfigurationAdapter(EnvironmentVerifier owner) => _owner = owner;

        public bool EnsureFirewall(int port) => _owner.EnsureFirewallLoopbackRule();
        public bool TryReadDword(string keyPath, string name, out int? value) =>
            EnvironmentVerifier.TryReadDword(keyPath, name, out value);
        public bool SetDword(string keyPath, string name, int value) =>
            EnvironmentVerifier.SetDword(keyPath, name, value);
        public bool DisableRdpWrapperHook() => _owner.DisableRdpWrapperHook();
        public bool RestartTermService() => _owner.RestartTermService();
        public bool EnableChildSessions() => _owner._sessionManager.EnableChildSessions();
    }

    /// <summary>
    /// Detects whether TermService's ServiceDll has been hooked by RDP Wrapper
    /// (TermWrap.dll). When hooked, the child-session broker cannot create child
    /// sessions even though WTSIsChildSessionsEnabled returns true and the user
    /// is non-elevated — the broker returns errConnectToServer (516). Per
    /// BetterGI docs, RDP Wrapper and child sessions are mutually exclusive:
    /// use one or the other, not both.
    /// </summary>
    public EnvCheckResult CheckRdpWrapperHook()
    {
        const string key = RegistryKeys.TermServiceParameters;
        const string valueName = RegistryKeys.ServiceDll;
        try
        {
            using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(
                Microsoft.Win32.RegistryHive.LocalMachine,
                Microsoft.Win32.RegistryView.Registry64);
            using var k = baseKey.OpenSubKey(key);
            var serviceDll = k?.GetValue(valueName) as string;
            // Match BOTH wrapper families: sergiye's TermWrap.dll and classic
            // stascorp rdpwrap.dll replace ServiceDll the same way, and both break
            // the child-session broker (keep in sync with
            // RdpWrapperInstaller.IsWrapperHookInstalled).
            var hooked = IsKnownWrapperServiceDll(serviceDll);
            if (hooked)
            {
                return new(
                    "WrapperHook",
                    Loc.T("Chk_WrapperHook"),
                    false,
                    Loc.F("Chk_HookActive", serviceDll));
            }
            return new(
                "WrapperHook",
                Loc.T("Chk_WrapperHook"),
                true,
                serviceDll is null
                    ? Loc.T("Chk_HookNoDll")
                    : Loc.F("Chk_HookNone", serviceDll));
        }
        catch (Exception ex)
        {
            return new("WrapperHook", Loc.T("Chk_WrapperHook"), false, Loc.F("Env_CheckFailed", ex.Message));
        }
    }

    /// <summary>
    /// The single wrapper-family rule: both sergiye's TermWrap.dll and classic
    /// stascorp rdpwrap.dll replace TermService's ServiceDll the same way, so
    /// detection, disable and installer state all consult this one predicate.
    /// </summary>
    internal static bool IsKnownWrapperServiceDll(string? serviceDll) =>
        !string.IsNullOrEmpty(serviceDll)
        && (serviceDll.IndexOf("TermWrap", StringComparison.OrdinalIgnoreCase) >= 0
            || serviceDll.IndexOf("rdpwrap", StringComparison.OrdinalIgnoreCase) >= 0);

    /// <summary>
    /// Disables the RDP Wrapper TermWrap.dll hook by restoring TermService's
    /// ServiceDll back to %SystemRoot%\System32\termsrv.dll. Requires admin.
    /// After this, TermService must be restarted (the caller will do so).
    /// </summary>
    public bool DisableRdpWrapperHook()
    {
        const string key = RegistryKeys.TermServiceParameters;
        const string valueName = RegistryKeys.ServiceDll;
        var originalDll = System.IO.Path.Combine(
            Environment.SystemDirectory, "termsrv.dll");
        try
        {
            using var baseKey = Microsoft.Win32.RegistryKey.OpenBaseKey(
                Microsoft.Win32.RegistryHive.LocalMachine,
                Microsoft.Win32.RegistryView.Registry64);
            using var k = baseKey.OpenSubKey(key, writable: true);
            if (k is null)
            {
                _logger.LogError("DisableRdpWrapperHook: cannot open {Key}", key);
                return false;
            }
            var current = k.GetValue(valueName) as string;
            if (!IsKnownWrapperServiceDll(current))
            {
                _logger.LogInformation("RDP Wrapper hook not active; nothing to disable");
                return true;
            }
            k.SetValue(valueName, originalDll, Microsoft.Win32.RegistryValueKind.ExpandString);
            _logger.LogInformation("Restored TermService ServiceDll to {Path}", originalDll);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "DisableRdpWrapperHook failed");
            return false;
        }
    }

    public bool RestartTermService()
    {
        try
        {
            using var sc = new System.ServiceProcess.ServiceController("TermService");
            if (sc.Status != System.ServiceProcess.ServiceControllerStatus.Running)
            {
                // A freshly-started service must actually reach Running before a
                // Stop is legal — stopping a StartPending service throws.
                sc.Start();
                sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
            }
            sc.Stop();
            sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(15));
            sc.Start();
            sc.WaitForStatus(System.ServiceProcess.ServiceControllerStatus.Running, TimeSpan.FromSeconds(15));
            _logger.LogInformation("TermService restarted");
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "TermService restart failed");
            return false;
        }
    }

    // ---- helpers ----

    private static int? ReadDword(string keyPath, string name)
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(keyPath);
            return key?.GetValue(name) as int?;
        }
        catch (Exception ex)
        {
            LogWarning(ex, $"ReadDword {keyPath}\\{name} failed");
            return null;
        }
    }

    private static bool SetDword(string keyPath, string name, int value)
    {
        try
        {
            using var key = Registry.LocalMachine.CreateSubKey(keyPath);
            key.SetValue(name, value, RegistryValueKind.DWord);
            return true;
        }
        catch (Exception ex)
        {
            LogWarning(ex, $"SetDword {keyPath}\\{name} failed");
            return false;
        }
    }

    private static bool TryReadDword(string keyPath, string name, out int? value)
    {
        value = ReadDword(keyPath, name);
        return value.HasValue;
    }

    /// <summary>Attribute-level verdict for the loopback block rule.</summary>

    /// <summary>
    /// Classifies a failure while LOOKING UP the rule. Only the documented
    /// not-found failure (HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND), usually mapped
    /// by .NET to FileNotFoundException) means Missing. Every other failure leaves
    /// the rule unreadable and fails closed.
    /// </summary>
    internal static FirewallRuleState ClassifyRuleLookupFailure(Exception ex) =>
        FirewallPolicy.ClassifyLookupFailure(ex);

    /// <summary>Compatibility wrapper; the exact-scope rule lives in FirewallPolicy.</summary>
    internal static bool LocalPortsExactly(string? ports, int port) =>
        FirewallPolicy.PortsExactly(ports, port);

    /// <summary>
    /// Exact single-port match: AkiSpace blocks ONLY the configured RDP port, so a
    /// Correct rule must carry exactly that port. A wildcard, a wider list ("3389,
    /// 3390"), a range ("3389-4000") or a malformed token would all block inbound
    /// traffic beyond the design intent — such a rule under our name is not the
    /// rule we install and must be recreated.
    /// </summary>
    internal static bool RemoteAddressesAreAny(string? remoteAddresses) =>
        FirewallPolicy.IsWildcard(remoteAddresses);

    /// <summary>NET_FW_PROFILE2_ALL — kept for tests that pin the SDK value.</summary>
    internal const int NetFwProfile2All = FirewallConstants.NetFwProfile2All;

    /// <summary>
    /// Reads one named rule into a complete attribute snapshot. Lookup failures are
    /// classified separately from attribute-read failures so a COM hiccup on an
    /// existing rule can never be mistaken for "missing" and trigger a repair.
    /// </summary>
    internal static bool TryReadRuleSnapshot(
        string ruleName,
        out FirewallRuleSnapshot? snapshot,
        out FirewallRuleState state)
    {
        snapshot = null;
        state = FirewallRuleState.Unknown;
        object? policyObj = null;
        object? rulesObj = null;
        object? ruleObj = null;
        try
        {
            var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: false);
            if (policyType is null) return false;
            policyObj = Activator.CreateInstance(policyType)!;
            dynamic policy = policyObj;
            dynamic rules = policy.Rules;
            rulesObj = rules;

            try
            {
                ruleObj = rules.Item(ruleName);
            }
            catch (Exception ex)
            {
                // ONLY this stage may decide Missing.
                state = FirewallPolicy.ClassifyLookupFailure(ex);
                return false;
            }

            try
            {
                dynamic rule = ruleObj!;
                snapshot = new FirewallRuleSnapshot(
                    Enabled: Convert.ToBoolean(rule.Enabled, CultureInfo.InvariantCulture),
                    Action: Convert.ToInt32(rule.Action, CultureInfo.InvariantCulture),
                    Direction: Convert.ToInt32(rule.Direction, CultureInfo.InvariantCulture),
                    Protocol: Convert.ToInt32(rule.Protocol, CultureInfo.InvariantCulture),
                    LocalPorts: Convert.ToString(rule.LocalPorts, CultureInfo.InvariantCulture),
                    RemotePorts: Convert.ToString(rule.RemotePorts, CultureInfo.InvariantCulture),
                    RemoteAddresses: Convert.ToString(rule.RemoteAddresses, CultureInfo.InvariantCulture),
                    LocalAddresses: Convert.ToString(rule.LocalAddresses, CultureInfo.InvariantCulture),
                    Profiles: Convert.ToInt32(rule.Profiles, CultureInfo.InvariantCulture),
                    ApplicationName: Convert.ToString(rule.ApplicationName, CultureInfo.InvariantCulture),
                    ServiceName: Convert.ToString(rule.ServiceName, CultureInfo.InvariantCulture),
                    InterfaceTypes: Convert.ToString(rule.InterfaceTypes, CultureInfo.InvariantCulture),
                    Interfaces: Convert.ToString(rule.Interfaces, CultureInfo.InvariantCulture));
                state = FirewallRuleState.Incorrect; // caller evaluates the attributes
                return true;
            }
            catch (Exception ex)
            {
                // The rule exists but could not be read (RPC/ACL/COM). Never Missing:
                // the repair path would delete a rule it could not see.
                LogWarning(ex, $"Firewall rule '{ruleName}' exists but its attributes could not be read");
                state = FirewallRuleState.Unknown;
                return false;
            }
        }
        catch (Exception ex)
        {
            // Activation/enumeration failed BEFORE a lookup: not a not-found verdict.
            LogWarning(ex, "Firewall COM API unavailable while reading rule state");
            state = FirewallRuleState.Unknown;
            return false;
        }
        finally
        {
            ReleaseComObject(ruleObj);
            ReleaseComObject(rulesObj);
            ReleaseComObject(policyObj);
        }
    }

    /// <summary>Attribute verdict for one app-owned rule/protocol.</summary>
    internal static FirewallRuleState GetFirewallRuleState(string ruleName, int port, int protocol) =>
        TryReadRuleSnapshot(ruleName, out var snapshot, out var state)
            ? FirewallPolicy.Evaluate(snapshot!, port, protocol)
            : state;

    /// <summary>
    /// A rule only protects anything while Windows Firewall is enabled for every
    /// profile. null means the API could not answer (fail closed).
    /// </summary>
    internal static bool? AreAllFirewallProfilesEnabled()
    {
        object? policyObj = null;
        try
        {
            var policyType = Type.GetTypeFromProgID("HNetCfg.FwPolicy2", throwOnError: false);
            if (policyType is null) return null;
            policyObj = Activator.CreateInstance(policyType)!;
            dynamic policy = policyObj;
            foreach (var profile in new[]
                     {
                         FirewallConstants.ProfileDomain,
                         FirewallConstants.ProfilePrivate,
                         FirewallConstants.ProfilePublic,
                     })
            {
                if (!Convert.ToBoolean(policy.FirewallEnabled[profile], CultureInfo.InvariantCulture))
                    return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            LogWarning(ex, "Could not read effective firewall profile state");
            return null;
        }
        finally
        {
            ReleaseComObject(policyObj);
        }
    }

    /// <summary>Best-effort deterministic RCW release; GC remains the fallback.</summary>
    private static void ReleaseComObject(object? rcw)
    {
        if (rcw is null || !System.Runtime.InteropServices.Marshal.IsComObject(rcw)) return;
        try { System.Runtime.InteropServices.Marshal.FinalReleaseComObject(rcw); }
        catch { /* already released */ }
    }

    private bool EnsureFirewallLoopbackRule()
    {
        try
        {
            var port = _sessionManager.GetConfiguredRdpPort();
            const string tcpName = "AkiSpace RDP Loopback";
            const string udpName = "AkiSpace RDP Loopback (UDP)";

            // A rule protects nothing while Windows Firewall is disabled for a
            // profile. Probe that first; unknown means fail closed.
            var profilesEnabled = AreAllFirewallProfilesEnabled();
            if (profilesEnabled != true)
            {
                LogWarning(profilesEnabled is null
                    ? "Firewall profile state unreadable; cannot verify the protection"
                    : "Windows Firewall is disabled for at least one profile; the block rule cannot protect the port");
                return false;
            }

            var tcp = GetFirewallRuleState(tcpName, port, FirewallConstants.ProtocolTcp);
            var udp = GetFirewallRuleState(udpName, port, FirewallConstants.ProtocolUdp);

            // Unknown: the live rule cannot be read. Deleting by name would blindly
            // remove a possibly-correct rule and adding a duplicate would leave two
            // same-name rules, so repair fails closed.
            if (tcp == FirewallRuleState.Unknown || udp == FirewallRuleState.Unknown)
            {
                LogWarning("Firewall rule state unreadable (COM API unavailable); cannot verify or repair");
                return false;
            }

            if (tcp == FirewallRuleState.Correct && udp == FirewallRuleState.Correct)
                return true;

            // Replace BOTH app-owned names when either has wrong attributes, so the
            // pair always describes one coherent policy. Only app-owned rules are
            // touched; Windows' localized built-in rules are neither inspected nor
            // deleted (block rules already take precedence).
            if (tcp == FirewallRuleState.Incorrect || udp == FirewallRuleState.Incorrect)
            {
                LogWarning("Firewall rules exist with wrong attributes; replacing the app-owned pair");
                RunNetsh($"advfirewall firewall delete rule name=\"{tcpName}\"", 10000);
                RunNetsh($"advfirewall firewall delete rule name=\"{udpName}\"", 10000);
                tcp = FirewallRuleState.Missing;
                udp = FirewallRuleState.Missing;
            }

            if (tcp != FirewallRuleState.Correct
                && !RunNetsh(FirewallPolicy.BuildAddRule(tcpName, port, "TCP"), 15000))
            {
                return false;
            }
            if (udp != FirewallRuleState.Correct
                && !RunNetsh(FirewallPolicy.BuildAddRule(udpName, port, "UDP"), 15000))
            {
                return false;
            }

            // Post-fix verification is attribute-level: a rule that merely EXISTS
            // (netsh names are not unique) proves nothing.
            var finalTcp = GetFirewallRuleState(tcpName, port, FirewallConstants.ProtocolTcp);
            var finalUdp = GetFirewallRuleState(udpName, port, FirewallConstants.ProtocolUdp);
            if (AreAllFirewallProfilesEnabled() == true
                && finalTcp == FirewallRuleState.Correct
                && finalUdp == FirewallRuleState.Correct)
            {
                return true;
            }

            LogWarning($"Firewall fix ran but post-fix verification says TCP={finalTcp}, UDP={finalUdp}; not reporting success");
            return false;
        }
        catch (Exception ex)
        {
            LogWarning(ex, "EnsureFirewallLoopbackRule failed");
            return false;
        }
    }

    /// <summary>
    /// Builds the legacy TCP netsh "add rule" argument string. Public so SelfTest
    /// can assert the rule honors the configured RDP port. The production repair
    /// path uses <see cref="FirewallPolicy.BuildAddRule"/> for both protocols.
    /// </summary>
    public static string BuildFirewallAddRule(string name, string action, int port, string remoteIp)
    {
        var remote = remoteIp == "any" ? string.Empty : $" remoteip={remoteIp}";
        return $"advfirewall firewall add rule name=\"{name}\" dir=in action={action} " +
               $"protocol=TCP localport={port}{remote}";
    }

    private static bool RunNetsh(string args, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return false;
            // Drain BOTH streams concurrently: netsh writes to stdout/stderr and a
            // full pipe buffer would block it while we wait for exit — the same
            // deadlock FirewallRuleExists already avoids.
            var outTask = p.StandardOutput.ReadToEndAsync();
            var errTask = p.StandardError.ReadToEndAsync();
            var exited = p.WaitForExit(timeoutMs);
            if (!exited)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                try { p.WaitForExit(2000); } catch { }
                LogWarning($"netsh timed out after {timeoutMs}ms: {args}");
                return false;
            }
            _ = errTask.GetAwaiter().GetResult();
            _ = outTask.GetAwaiter().GetResult();
            // Read ExitCode only after a confirmed exit.
            return p.ExitCode == 0;
        }
        catch (Exception ex)
        {
            LogWarning(ex, $"netsh failed: {args}");
            return false;
        }
    }
}