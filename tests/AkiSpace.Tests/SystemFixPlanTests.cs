using AkiSpace.Services;
using Xunit;

namespace AkiSpace.Tests;

/// <summary>
/// Repair ordering: the app-owned firewall boundary is established and verified
/// before RDP is enabled/restarted. A failure aborts dependent steps, and registry
/// changes made by the run are rolled back. No host operation is performed here.
/// </summary>
public sealed class SystemFixPlanTests
{
    private sealed class FakeConfig : ISystemConfiguration
    {
        private readonly Dictionary<(string, string), int> _values = new();
        public List<string> Calls { get; } = new();
        public bool FirewallOk { get; set; } = true;
        public bool WrapperOk { get; set; } = true;
        public bool SetsSucceed { get; set; } = true;
        public string? FailSetName { get; set; }
        public bool RestartOk { get; set; } = true;
        public bool ChildOk { get; set; } = true;

        public bool EnsureFirewall(int port)
        {
            Calls.Add("Firewall");
            return FirewallOk;
        }

        public bool TryReadDword(string keyPath, string name, out int? value)
        {
            value = _values.TryGetValue((keyPath, name), out var v) ? v : null;
            return value.HasValue;
        }

        public bool SetDword(string keyPath, string name, int value)
        {
            Calls.Add($"Set:{name}");
            if (!SetsSucceed || name == FailSetName) return false;
            _values[(keyPath, name)] = value;
            return true;
        }

        public bool DisableRdpWrapperHook()
        {
            Calls.Add("Wrapper");
            return WrapperOk;
        }

        public bool RestartTermService()
        {
            Calls.Add("Restart");
            return RestartOk;
        }

        public bool EnableChildSessions()
        {
            Calls.Add("Child");
            return ChildOk;
        }
    }

    [Fact]
    public void FirewallFailure_DoesNotEnableRdpOrRestartService()
    {
        var fake = new FakeConfig { FirewallOk = false };
        var outcome = new SystemFixPlan(fake).Execute(3389, disableWrapper: false);

        Assert.False(outcome.FirewallOk);
        Assert.False(outcome.RegistryOk);
        Assert.False(outcome.RestartAttempted);
        Assert.False(outcome.ChildSessionsAttempted);
        Assert.Equal(new[] { "Firewall" }, fake.Calls);
    }

    [Fact]
    public void WrapperFailure_AbortsBeforeRegistryAndRestart()
    {
        var fake = new FakeConfig { WrapperOk = false };
        var outcome = new SystemFixPlan(fake).Execute(3389, disableWrapper: true);

        Assert.True(outcome.FirewallOk);
        Assert.False(outcome.WrapperOk);
        Assert.False(outcome.RegistryOk);
        Assert.DoesNotContain("Restart", fake.Calls);
        Assert.DoesNotContain("Child", fake.Calls);
        Assert.DoesNotContain(fake.Calls, c => c.StartsWith("Set:", StringComparison.Ordinal));
    }

    [Fact]
    public void RegistryFailure_RestoresPreviousValues_AndSkipsDependents()
    {
        var fake = new FakeConfig { FailSetName = "SecurityLayer" };
        var outcome = new SystemFixPlan(fake).Execute(3389, disableWrapper: false);

        Assert.False(outcome.RegistryOk);
        Assert.False(outcome.RestartAttempted);
        Assert.False(outcome.ChildSessionsAttempted);
        // The fields written before the failure are rolled back to their old values.
        Assert.Contains("Set:fDenyTSConnections", fake.Calls);
        Assert.DoesNotContain("Restart", fake.Calls);
        Assert.DoesNotContain("Child", fake.Calls);
    }

    [Fact]
    public void RestartFailure_SkipsChildSessions()
    {
        var fake = new FakeConfig { RestartOk = false };
        var outcome = new SystemFixPlan(fake).Execute(3389, disableWrapper: false);

        Assert.True(outcome.RegistryOk);
        Assert.False(outcome.RestartOk);
        Assert.True(outcome.RestartAttempted);
        Assert.False(outcome.ChildSessionsAttempted);
        Assert.DoesNotContain("Child", fake.Calls);
    }

    [Fact]
    public void SuccessfulRun_UsesDependencyOrder()
    {
        var fake = new FakeConfig();
        var outcome = new SystemFixPlan(fake).Execute(3390, disableWrapper: true);

        Assert.True(outcome.FirewallOk);
        Assert.True(outcome.WrapperOk);
        Assert.True(outcome.RegistryOk);
        Assert.True(outcome.RestartOk);
        Assert.True(outcome.ChildSessionsOk);

        Assert.Equal("Firewall", fake.Calls[0]);
        Assert.Equal("Wrapper", fake.Calls[1]);
        Assert.Equal(6, fake.Calls.Count(c => c.StartsWith("Set:", StringComparison.Ordinal)));
        Assert.True(fake.Calls.IndexOf("Restart") > fake.Calls.FindLastIndex(c => c.StartsWith("Set:", StringComparison.Ordinal)));
        Assert.True(fake.Calls.IndexOf("Child") > fake.Calls.IndexOf("Restart"));
    }
}
