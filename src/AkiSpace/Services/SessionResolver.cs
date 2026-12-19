using System.Runtime.InteropServices;
using AkiSpace.Native;
using Microsoft.Extensions.Logging;

namespace AkiSpace.Services;

/// <summary>One WTS session as needed for launch targeting.</summary>
public sealed record WtsSessionInfo(uint SessionId, string? UserName, int State)
{
    public bool IsActive => State == (int)WtsApi.WTS_CONNECTSTATE_CLASS.Active;
}

/// <summary>Test seam over WTS enumeration.</summary>
public interface ISessionInventory
{
    IReadOnlyList<WtsSessionInfo> GetSessions();
}

/// <summary>Read-only WTS inventory. Any failure yields an empty list (resolver fails closed).</summary>
public sealed class WindowsSessionInventory : ISessionInventory
{
    private readonly Microsoft.Extensions.Logging.ILogger<WindowsSessionInventory> _logger;

    public WindowsSessionInventory(Microsoft.Extensions.Logging.ILogger<WindowsSessionInventory> logger)
        => _logger = logger;

    public IReadOnlyList<WtsSessionInfo> GetSessions()
    {
        var result = new List<WtsSessionInfo>();
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!WtsApi.WTSEnumerateSessions(IntPtr.Zero, 0, 1, out buffer, out var count))
            {
                _logger.LogDebug("WTSEnumerateSessions failed, Win32 error {Error}", Marshal.GetLastWin32Error());
                return result;
            }

            var size = Marshal.SizeOf<WtsApi.WTS_SESSION_INFO>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WtsApi.WTS_SESSION_INFO>(buffer + i * size);
                result.Add(new WtsSessionInfo(info.SessionId, QueryUserName(info.SessionId), (int)info.State));
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "WTS session enumeration failed");
        }
        finally
        {
            if (buffer != IntPtr.Zero) WtsApi.WTSFreeMemory(buffer);
        }
        return result;
    }

    private static string? QueryUserName(uint sessionId)
    {
        IntPtr buffer = IntPtr.Zero;
        try
        {
            if (!WtsApi.WTSQuerySessionInformation(
                    IntPtr.Zero, sessionId, WtsApi.WTSUserName, out buffer, out _))
            {
                return null;
            }
            return Marshal.PtrToStringUni(buffer);
        }
        finally
        {
            if (buffer != IntPtr.Zero) WtsApi.WTSFreeMemory(buffer);
        }
    }
}

/// <summary>
/// Resolves the session a launched process/agent must target. A Standard-RDP
/// session created via TermWrap is not guaranteed to be a WTS "child session", so
/// the child id is only the first choice; otherwise an ACTIVE session owned by the
/// configured clone account is used. Ambiguity fails closed rather than guessing.
/// </summary>
public sealed class SessionResolver
{
    private readonly ChildSessionManager _childSessions;
    private readonly ISessionInventory _inventory;

    public SessionResolver(ChildSessionManager childSessions, ISessionInventory inventory)
    {
        _childSessions = childSessions;
        _inventory = inventory;
    }

    public uint? Resolve(ConnectionMode mode, string? cloneUsername)
    {
        if (mode == ConnectionMode.ChildSession)
            return _childSessions.TryGetChildSessionId();

        // Standard RDP: a child id is still the most precise signal when present.
        if (_childSessions.TryGetChildSessionId() is { } child) return child;

        return SelectStandardSession(_inventory.GetSessions(), cloneUsername);
    }

    /// <summary>Pure selection: exactly one active session for the clone account.</summary>
    public static uint? SelectStandardSession(IEnumerable<WtsSessionInfo> sessions, string? cloneUsername)
    {
        if (string.IsNullOrWhiteSpace(cloneUsername)) return null;
        var wanted = cloneUsername.Trim();
        // SAM lookups may yield MACHINE\user while settings usually hold "user".
        var wantedLeaf = wanted.Contains('\\') ? wanted[(wanted.LastIndexOf('\\') + 1)..] : wanted;

        var matches = sessions
            .Where(s => s.IsActive && !string.IsNullOrWhiteSpace(s.UserName))
            .Where(s =>
            {
                var user = s.UserName!.Trim();
                var leaf = user.Contains('\\') ? user[(user.LastIndexOf('\\') + 1)..] : user;
                return leaf.Equals(wantedLeaf, StringComparison.OrdinalIgnoreCase)
                       || user.Equals(wanted, StringComparison.OrdinalIgnoreCase);
            })
            .Select(s => s.SessionId)
            .Distinct()
            .ToArray();

        return matches.Length == 1 ? matches[0] : null;
    }
}
