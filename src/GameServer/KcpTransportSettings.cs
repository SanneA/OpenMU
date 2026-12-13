// <copyright file="KcpTransportSettings.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer;

using System.Globalization;

/// <summary>
/// Reads the experimental KCP transport settings from the environment.
/// </summary>
/// <remarks>
/// KCP is opt-in so that the TCP transport remains the default and fallback for
/// the original game clients. The variable contains a semicolon or comma
/// separated list of <c>serverId:port</c> entries, for example
/// <c>OPENMU_KCP_PORTS=1:55901;2:55902</c>.
/// </remarks>
public static class KcpTransportSettings
{
    /// <summary>
    /// The name of the environment variable which configures the KCP ports.
    /// </summary>
    public const string EnvironmentVariableName = "OPENMU_KCP_PORTS";

    /// <summary>
    /// Gets the configured KCP port of the specified game server, or <c>null</c> when KCP is disabled for it.
    /// </summary>
    /// <param name="serverId">The game server id.</param>
    /// <returns>The UDP port, or <c>null</c>.</returns>
    public static int? GetPort(ushort serverId)
    {
        var value = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        foreach (var entry in value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var parts = entry.Split([':', '='], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length == 2
                && ushort.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var configuredServerId)
                && configuredServerId == serverId
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
                && port is > 0 and <= ushort.MaxValue)
            {
                return port;
            }
        }

        return null;
    }
}
