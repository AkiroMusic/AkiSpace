using System.Globalization;

namespace AkiSpace.Controls;

/// <summary>
/// Documented MSTSC <c>Connected</c> phases. The property is a <c>short</c>:
/// 0 = disconnected, 1 = connected, 2 = establishing a connection. Treating any
/// nonzero value as connected makes a negotiating control look ready and clears
/// the caller's connect timeout while the dial is still in flight.
/// </summary>
public enum RdpConnectionPhase
{
    Disconnected = 0,
    Connected = 1,
    Establishing = 2,
}

internal static class RdpConnectionState
{
    /// <summary>Maps the COM value to the documented phase. Unknown values fail closed.</summary>
    public static RdpConnectionPhase FromComValue(object? value)
    {
        int raw;
        try
        {
            raw = value switch
            {
                bool b => b ? 1 : 0,
                // Some marshaling paths expose VARIANT_TRUE (-1) even though the
                // documented property contract is 0/1/2. Accept it as connected.
                _ => Convert.ToInt32(value, CultureInfo.InvariantCulture),
            };
        }
        catch (Exception)
        {
            return RdpConnectionPhase.Disconnected;
        }

        return raw switch
        {
            1 or -1 => RdpConnectionPhase.Connected,
            2 => RdpConnectionPhase.Establishing,
            _ => RdpConnectionPhase.Disconnected,
        };
    }
}
