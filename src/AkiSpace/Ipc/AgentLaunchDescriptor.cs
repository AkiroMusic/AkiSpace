using System.Text.Json;

namespace AkiSpace.Ipc;

/// <summary>
/// Protected launch handoff for the replay agent. It carries the pipe name,
/// nonce, owner identity (PID + start time), target session id and a heartbeat
/// path. The file itself is DACL-restricted and is deleted as soon as the agent
/// reads it, so neither the nonce nor the owner metadata appears on argv.
/// </summary>
public sealed record AgentLaunchDescriptor(
    int Version,
    string PipeName,
    string NonceBase64,
    int OwnerPid,
    long OwnerStartUtcTicks,
    uint SessionId,
    string LaunchId,
    string HeartbeatPath)
{
    public const int CurrentVersion = 1;
    private const int MaxFileBytes = 8 * 1024;

    public byte[]? TryGetNonce()
    {
        try
        {
            var nonce = Convert.FromBase64String(NonceBase64);
            return nonce.Length == 32 ? nonce : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// Reads and validates a descriptor, then deletes the file (secret-on-disk
    /// lifetime ends here). Returns null on any malformed/oversized/unreadable
    /// input — the agent then exits cleanly instead of guessing a pipe/grant.
    /// </summary>
    public static AgentLaunchDescriptor? ReadAndDelete(string path, out string? error)
    {
        error = null;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = "launch descriptor not found";
                return null;
            }
            if (info.Length is <= 0 or > MaxFileBytes)
            {
                error = "launch descriptor has an invalid size";
                return null;
            }

            var json = File.ReadAllBytes(path);
            var descriptor = JsonSerializer.Deserialize<AgentLaunchDescriptor>(json);
            if (descriptor is null)
            {
                error = "launch descriptor is empty";
                return null;
            }
            if (descriptor.Version != CurrentVersion)
            {
                error = $"unsupported launch descriptor version {descriptor.Version}";
                return null;
            }
            if (string.IsNullOrWhiteSpace(descriptor.PipeName) || descriptor.PipeName.Length > 200)
            {
                error = "invalid pipe name";
                return null;
            }
            if (descriptor.TryGetNonce() is null)
            {
                error = "invalid nonce";
                return null;
            }
            if (string.IsNullOrWhiteSpace(descriptor.HeartbeatPath)
                || !Path.IsPathFullyQualified(descriptor.HeartbeatPath))
            {
                error = "invalid heartbeat path";
                return null;
            }
            return descriptor;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name;
            return null;
        }
        finally
        {
            try { File.Delete(path); } catch { /* best-effort */ }
        }
    }
}
