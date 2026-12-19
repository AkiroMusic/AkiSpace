using AkiSpace.Native;
using AkiSpace.Services;
using Xunit;

namespace AkiSpace.Tests;

/// <summary>
/// Standard-RDP session targeting must not assume a WTS child session exists.
/// The resolver accepts exactly one ACTIVE session owned by the configured clone
/// account and fails closed on ambiguity.
/// </summary>
public sealed class SessionResolverTests
{
    private const int Active = (int)WtsApi.WTS_CONNECTSTATE_CLASS.Active;
    private const int Disconnected = (int)WtsApi.WTS_CONNECTSTATE_CLASS.Disconnected;

    private static WtsSessionInfo Session(uint id, string? user, int state = Active) =>
        new(id, user, state);

    [Fact]
    public void SingleActiveSessionForCloneAccount_IsSelected()
    {
        var sessions = new[]
        {
            Session(1, "Akiro"),
            Session(2, @"MACHINE\AkiSpaceUser"),
            Session(3, "SomeoneElse"),
        };
        Assert.Equal(2u, SessionResolver.SelectStandardSession(sessions, "AkiSpaceUser"));
    }

    [Fact]
    public void DomainQualifiedSetting_MatchesLeafUser()
    {
        var sessions = new[] { Session(4, "AkiSpaceUser") };
        Assert.Equal(4u, SessionResolver.SelectStandardSession(sessions, @"MACHINE\AkiSpaceUser"));
    }

    [Fact]
    public void MatchIsCaseInsensitive()
    {
        var sessions = new[] { Session(5, "akispaceuser") };
        Assert.Equal(5u, SessionResolver.SelectStandardSession(sessions, "AkiSpaceUser"));
    }

    [Fact]
    public void DisconnectedSession_IsIgnored()
    {
        var sessions = new[] { Session(6, "AkiSpaceUser", Disconnected) };
        Assert.Null(SessionResolver.SelectStandardSession(sessions, "AkiSpaceUser"));
    }

    [Fact]
    public void TwoActiveSessionsForSameAccount_FailClosed()
    {
        var sessions = new[]
        {
            Session(7, "AkiSpaceUser"),
            Session(8, "AkiSpaceUser"),
        };
        Assert.Null(SessionResolver.SelectStandardSession(sessions, "AkiSpaceUser"));
    }

    [Fact]
    public void MissingAccountOrUsername_ReturnsNull()
    {
        Assert.Null(SessionResolver.SelectStandardSession(Array.Empty<WtsSessionInfo>(), "AkiSpaceUser"));
        Assert.Null(SessionResolver.SelectStandardSession(new[] { Session(9, "AkiSpaceUser") }, null));
        Assert.Null(SessionResolver.SelectStandardSession(new[] { Session(9, "AkiSpaceUser") }, " "));
    }
}
