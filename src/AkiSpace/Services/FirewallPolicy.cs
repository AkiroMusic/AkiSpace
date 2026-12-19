using System.Globalization;
using System.Runtime.InteropServices;

namespace AkiSpace.Services;

/// <summary>Attribute-level verdict for an app-owned firewall rule.</summary>
internal enum FirewallRuleState
{
    Missing,
    Correct,
    Incorrect,
    Unknown,
}

/// <summary>
/// The attributes that decide whether a rule enforces the loopback-only design.
/// Name alone proves nothing: an Allow rule, a narrowed port, a restricted remote
/// address or a disabled profile all keep the same name while changing the policy.
/// </summary>
internal sealed record FirewallRuleSnapshot(
    bool Enabled,
    int Action,
    int Direction,
    int Protocol,
    string? LocalPorts,
    string? RemotePorts,
    string? RemoteAddresses,
    string? LocalAddresses,
    int Profiles,
    string? ApplicationName,
    string? ServiceName,
    string? InterfaceTypes,
    string? Interfaces);

/// <summary>Windows Firewall constants, pinned to the SDK documentation.</summary>
internal static class FirewallConstants
{
    // icftypes.h: NET_FW_ACTION_BLOCK = 0, NET_FW_ACTION_ALLOW = 1.
    public const int ActionBlock = 0;
    public const int ActionAllow = 1;

    // icftypes.h: NET_FW_RULE_DIR_IN = 1.
    public const int DirectionIn = 1;

    // winsock / NetFwRule protocol numbers.
    public const int ProtocolTcp = 6;
    public const int ProtocolUdp = 17;

    // icftypes.h NET_FW_PROFILE_TYPE2: Domain=0x1, Private=0x2, Public=0x4.
    public const int ProfileDomain = 0x1;
    public const int ProfilePrivate = 0x2;
    public const int ProfilePublic = 0x4;
    public const int AllProfiles = ProfileDomain | ProfilePrivate | ProfilePublic;

    /// <summary>NET_FW_PROFILE2_ALL — the value netfw.h defines for "all profiles".</summary>
    public const int NetFwProfile2All = unchecked((int)0x7FFFFFFF);

    /// <summary>
    /// INetFwRules::Item documents HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND) for a
    /// missing rule. .NET usually surfaces that as FileNotFoundException, but the
    /// raw HRESULT can still appear when the error crosses a COM boundary.
    /// </summary>
    public const int ErrorFileNotFound = unchecked((int)0x80070002);
}

/// <summary>Pure firewall tri-state decisions; no COM or process side effects.</summary>
internal static class FirewallPolicy
{
    /// <summary>
    /// True when the port list is exactly one numeric occurrence of the target
    /// port (duplicates and leading zeros are numerically equivalent), and nothing
    /// else. Wildcards, ranges and wider lists block more than the design intends.
    /// </summary>
    public static bool PortsExactly(string? ports, int port)
    {
        if (string.IsNullOrWhiteSpace(ports)) return false;
        var tokens = ports.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0) return false;
        foreach (var raw in tokens)
        {
            if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
                || value != port)
                return false;
        }
        return true;
    }

    /// <summary>Only "*" keeps the block unrestricted in that dimension.</summary>
    public static bool IsWildcard(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Trim() == "*";

    private static bool IsUnrestricted(string? value, params string[] allowed)
    {
        if (string.IsNullOrWhiteSpace(value)) return true;
        var trimmed = value.Trim();
        return allowed.Any(a => trimmed.Equals(a, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A rule is Correct only when it is an enabled, inbound BLOCK for the exact
    /// protocol/port, applies to every profile and is not narrowed by addresses,
    /// program, service or interface constraints.
    /// </summary>
    public static FirewallRuleState Evaluate(FirewallRuleSnapshot rule, int port, int protocol)
    {
        if (rule.Action != FirewallConstants.ActionBlock) return FirewallRuleState.Incorrect;
        if (!rule.Enabled
            || rule.Direction != FirewallConstants.DirectionIn
            || rule.Protocol != protocol
            || !PortsExactly(rule.LocalPorts, port)
            || !IsWildcard(rule.RemotePorts)
            || !IsWildcard(rule.RemoteAddresses)
            || !IsWildcard(rule.LocalAddresses)
            || (rule.Profiles & FirewallConstants.AllProfiles) != FirewallConstants.AllProfiles
            || !IsUnrestricted(rule.ApplicationName, "*", "Any")
            || !IsUnrestricted(rule.ServiceName, "*", "Any")
            || !IsUnrestricted(rule.InterfaceTypes, "*", "All", "Any")
            || !IsUnrestricted(rule.Interfaces, "*", "All", "Any"))
        {
            return FirewallRuleState.Incorrect;
        }
        return FirewallRuleState.Correct;
    }

    /// <summary>
    /// Only a documented not-found lookup failure means Missing. Any other failure
    /// (access denied, RPC unavailable, malformed object) leaves the rule unreadable
    /// and must fail closed — never authorize a delete or duplicate create.
    /// </summary>
    public static FirewallRuleState ClassifyLookupFailure(Exception ex)
    {
        if (ex is FileNotFoundException) return FirewallRuleState.Missing;
        return ex.HResult == FirewallConstants.ErrorFileNotFound
            ? FirewallRuleState.Missing
            : FirewallRuleState.Unknown;
    }

    /// <summary>Builds one app-owned block rule (TCP or UDP) for the configured port.</summary>
    public static string BuildAddRule(string name, int port, string protocol) =>
        $"advfirewall firewall add rule name=\"{name}\" dir=in action=block " +
        $"protocol={protocol} localport={port} remoteip=any profile=any";
}
