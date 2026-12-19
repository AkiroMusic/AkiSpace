using System.Runtime.InteropServices;
using AkiSpace.Services;
using Xunit;

namespace AkiSpace.Tests;

/// <summary>
/// Firewall policy regressions. The rule is correct only when it is an enabled,
/// inbound BLOCK for the exact protocol/port, applies to every profile and is not
/// narrowed by addresses/program/service/interface constraints. The documented
/// Windows values are pinned here as documentation pins — real COM behaviour is a
/// Windows VM acceptance item, not something a unit test can prove.
/// </summary>
public sealed class FirewallRuleValidationTests
{
    private static FirewallRuleSnapshot Block(
        int port = 3389,
        int protocol = FirewallConstants.ProtocolTcp,
        int action = FirewallConstants.ActionBlock,
        bool enabled = true,
        int profiles = FirewallConstants.AllProfiles,
        string remote = "*",
        string local = "*",
        string? application = null,
        string? service = null,
        string? interfaceTypes = null,
        string? interfaces = null) =>
        new(
            Enabled: enabled,
            Action: action,
            Direction: FirewallConstants.DirectionIn,
            Protocol: protocol,
            LocalPorts: port.ToString(),
            RemotePorts: "*",
            RemoteAddresses: remote,
            LocalAddresses: local,
            Profiles: profiles,
            ApplicationName: application,
            ServiceName: service,
            InterfaceTypes: interfaceTypes,
            Interfaces: interfaces);

    [Theory]
    [InlineData("3389", 3389, true)]
    [InlineData(" 3389 ", 3389, true)]
    [InlineData("13389", 3389, false)]
    [InlineData("33890", 3389, false)]
    [InlineData("3389,3390", 3389, false)]
    [InlineData("13389,3389", 3389, false)]
    [InlineData("3300-3500", 3389, false)]
    [InlineData("*", 3389, false)]
    [InlineData("", 3389, false)]
    [InlineData(null, 3389, false)]
    [InlineData("abc", 3389, false)]
    [InlineData("3389,abc", 3389, false)]
    [InlineData("3389-3300", 3389, false)]
    [InlineData("-3389", 3389, false)]
    [InlineData("3389-", 3389, false)]
    [InlineData(" , ,", 3389, false)]
    [InlineData("03389", 3389, true)]
    public void PortsExactly_RequiresExactSinglePortScope(string? ports, int port, bool expected)
        => Assert.Equal(expected, EnvironmentVerifier.LocalPortsExactly(ports, port));

    [Theory]
    [InlineData("*", true)]
    [InlineData(" * ", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.0.0.0/8,192.168.1.0/24", false)]
    [InlineData("LocalSubnet", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void Wildcard_OnlyUnrestrictedScope(string? remote, bool expected)
        => Assert.Equal(expected, EnvironmentVerifier.RemoteAddressesAreAny(remote));

    [Fact]
    public void BlockRule_IsCorrect()
        => Assert.Equal(FirewallRuleState.Correct,
            FirewallPolicy.Evaluate(Block(), 3389, FirewallConstants.ProtocolTcp));

    [Fact]
    public void AllowRule_IsIncorrect_NotBlock()
        => Assert.Equal(FirewallRuleState.Incorrect,
            FirewallPolicy.Evaluate(Block(action: FirewallConstants.ActionAllow), 3389, FirewallConstants.ProtocolTcp));

    [Fact]
    public void SdkActionConstants_PinAllowOneAndBlockZero()
    {
        Assert.Equal(0, FirewallConstants.ActionBlock);
        Assert.Equal(1, FirewallConstants.ActionAllow);
        Assert.Equal(1, FirewallConstants.DirectionIn);
        Assert.Equal(6, FirewallConstants.ProtocolTcp);
        Assert.Equal(17, FirewallConstants.ProtocolUdp);
    }

    [Fact]
    public void ProfileMask_AnyRepresentationOfAllThreeProfilesIsCorrect()
    {
        Assert.Equal(FirewallRuleState.Correct,
            FirewallPolicy.Evaluate(Block(profiles: FirewallConstants.AllProfiles), 3389, 6));
        Assert.Equal(FirewallRuleState.Correct,
            FirewallPolicy.Evaluate(Block(profiles: FirewallConstants.NetFwProfile2All), 3389, 6));
        Assert.Equal(FirewallRuleState.Incorrect,
            FirewallPolicy.Evaluate(Block(profiles: FirewallConstants.ProfileDomain), 3389, 6));
    }

    [Theory]
    [InlineData(false, true, 6, "*", "*", null, null, null, null)]
    [InlineData(true, true, 6, "13389", "*", null, null, null, null)]
    [InlineData(true, true, 6, "*", "127.0.0.1", null, null, null, null)]
    [InlineData(true, true, 6, "*", "*", "127.0.0.1", null, null, null)]
    [InlineData(true, true, 6, "*", "*", null, @"C:\x.exe", null, null)]
    [InlineData(true, true, 6, "*", "*", null, null, "some-service", null)]
    [InlineData(true, true, 6, "*", "*", null, null, null, "LAN")]
    public void AnyNarrowingOrWrongAttribute_IsIncorrect(
        bool enabled, bool directionIn, int protocol, string localPorts, string remote,
        string? local, string? app, string? service, string? interfaces)
    {
        var rule = new FirewallRuleSnapshot(
            Enabled: enabled,
            Action: FirewallConstants.ActionBlock,
            Direction: directionIn ? FirewallConstants.DirectionIn : 2,
            Protocol: protocol,
            LocalPorts: localPorts,
            RemotePorts: "*",
            RemoteAddresses: remote,
            LocalAddresses: local,
            Profiles: FirewallConstants.AllProfiles,
            ApplicationName: app,
            ServiceName: service,
            InterfaceTypes: null,
            Interfaces: interfaces);

        Assert.Equal(FirewallRuleState.Incorrect, FirewallPolicy.Evaluate(rule, 3389, 6));
    }

    [Fact]
    public void TcpAndUdpAreEvaluatedSeparately()
    {
        var tcp = Block(protocol: FirewallConstants.ProtocolTcp);
        Assert.Equal(FirewallRuleState.Correct, FirewallPolicy.Evaluate(tcp, 3389, 6));
        Assert.NotEqual(FirewallRuleState.Correct, FirewallPolicy.Evaluate(tcp, 3389, 17));
    }

    [Fact]
    public void RuleLookup_DocumentedNotFoundHresult_ClassifiedMissing()
    {
        var ex = new COMException("not found", FirewallConstants.ErrorFileNotFound);
        Assert.Equal(FirewallRuleState.Missing, EnvironmentVerifier.ClassifyRuleLookupFailure(ex));
    }

    [Fact]
    public void RuleLookup_FileNotFoundException_ClassifiedMissing()
        => Assert.Equal(FirewallRuleState.Missing,
            EnvironmentVerifier.ClassifyRuleLookupFailure(new FileNotFoundException("rule missing")));

    [Fact]
    public void RuleLookup_UnrelatedFwpCode_IsNotTreatedAsMissing()
    {
        // 0x8032000F is FWP_E_NOT_FOUND, but INetFwRules::Item does not document it.
        // Without runtime evidence for this API, it must fail closed.
        var ex = new COMException("fwp not found", unchecked((int)0x8032000F));
        Assert.Equal(FirewallRuleState.Unknown, EnvironmentVerifier.ClassifyRuleLookupFailure(ex));
    }

    [Theory]
    [InlineData(unchecked((int)0x80070005))]
    [InlineData(unchecked((int)0x800706BA))]
    [InlineData(unchecked((int)0x80004005))]
    public void RuleLookup_AnyOtherFailure_ClassifiedUnknown_FailClosed(int hresult)
    {
        var ex = new COMException("boom", hresult);
        Assert.Equal(FirewallRuleState.Unknown, EnvironmentVerifier.ClassifyRuleLookupFailure(ex));
    }

    [Fact]
    public void NetFwProfile2All_IsWindowsSdkValue()
        => Assert.Equal(unchecked((int)0x7FFFFFFF), EnvironmentVerifier.NetFwProfile2All);

    [Fact]
    public void BuildAddRule_UsesExactPortAndProtocol()
    {
        var tcp = FirewallPolicy.BuildAddRule("AkiSpace RDP Loopback", 3390, "TCP");
        Assert.Contains("name=\"AkiSpace RDP Loopback\"", tcp);
        Assert.Contains("action=block", tcp);
        Assert.Contains("protocol=TCP", tcp);
        Assert.Contains("localport=3390", tcp);
        Assert.Contains("remoteip=any", tcp);
        Assert.Contains("profile=any", tcp);

        var udp = FirewallPolicy.BuildAddRule("AkiSpace RDP Loopback (UDP)", 3390, "UDP");
        Assert.Contains("protocol=UDP", udp);
    }
}
