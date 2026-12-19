using System.Security.Cryptography;
using System.Text;

namespace AkiSpace.Services;

/// <summary>
/// DPAPI-at-rest protection for the clone session password stored in
/// %APPDATA%\AkiSpace\settings.json. Uses <see cref="DataProtectionScope.CurrentUser"/>
/// so only the same Windows user can decrypt; copying the file to another
/// user account or machine returns the literal fallback string and triggers
/// a warning on the next connect.
///
/// Wire format: <c>DPAPI:&lt;base64&gt;</c>. Plaintext values (older settings.json
/// files) are accepted as-is on read; on next save they are upgraded to the
/// DPAPI form automatically.
/// </summary>
public static class SettingsProtection
{
    public const string Prefix = "DPAPI:";

    public enum PasswordStatus
    {
        Empty,
        PlaintextLegacy,
        Decoded,
        Unavailable,
    }

    /// <summary>
    /// Explicit credential state. Unavailable carries an EMPTY value — the caller
    /// must prompt again and must never submit the stored ciphertext as a password.
    /// </summary>
    public readonly record struct PasswordResult(PasswordStatus Status, string Value);

    /// <summary>Encrypts a plaintext value, returning <c>DPAPI:&lt;base64&gt;</c>.</summary>
    public static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return plaintext;
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        var protectedBytes = ProtectedData.Protect(bytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(protectedBytes);
    }

    /// <summary>
    /// Decodes a stored credential without ever returning ciphertext as plaintext.
    /// A failed DPAPI unprotect (different user/machine, corrupt blob) yields
    /// Unavailable with an empty value, so the connect flow re-prompts.
    /// </summary>
    public static PasswordResult Decode(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return new(PasswordStatus.Empty, string.Empty);
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
            return new(PasswordStatus.PlaintextLegacy, stored);

        try
        {
            var b64 = stored.Substring(Prefix.Length);
            var protectedBytes = Convert.FromBase64String(b64);
            var plainBytes = ProtectedData.Unprotect(protectedBytes, optionalEntropy: null, DataProtectionScope.CurrentUser);
            return new(PasswordStatus.Decoded, Encoding.UTF8.GetString(plainBytes));
        }
        catch
        {
            return new(PasswordStatus.Unavailable, string.Empty);
        }
    }

    /// <summary>
    /// Decrypts a <c>DPAPI:</c>-prefixed value back to plaintext. Kept for callers
    /// that only need the value; new code should use <see cref="Decode"/>.
    /// </summary>
    public static string Unprotect(string stored) => Decode(stored).Value;
}
