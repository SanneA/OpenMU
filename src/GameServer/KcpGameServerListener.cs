// <copyright file="KcpGameServerListener.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.GameServer;

using System.IO.Pipelines;
using Microsoft.Extensions.Logging;
using MUnique.OpenMU.DataModel.Configuration;
using MUnique.OpenMU.GameLogic;
using MUnique.OpenMU.GameServer.RemoteView;
using MUnique.OpenMU.Network;
using MUnique.OpenMU.Network.Kcp;
using MUnique.OpenMU.Network.PlugIns;
using MUnique.OpenMU.PlugIns;

/// <summary>
/// An experimental game server listener which accepts game clients over KCP (UDP).
/// </summary>
/// <remarks>
/// The TCP listener remains the default and the fallback for the original game
/// clients. This listener is intended for clients which explicitly support KCP.
/// It's enabled by the <c>OPENMU_KCP_PORTS</c> environment variable, for example
/// <c>1:55901;2:55902</c> for server ids 1 and 2.
/// </remarks>
public class KcpGameServerListener : IGameServerListener
{
    private readonly GameServerEndpoint _endPoint;
    private readonly IGameServerContext _gameContext;
    private readonly ILogger<KcpGameServerListener> _logger;
    private readonly ILoggerFactory _loggerFactory;
    private readonly int _port;
    private KcpUdpListener? _listener;

    /// <summary>
    /// Initializes a new instance of the <see cref="KcpGameServerListener" /> class.
    /// </summary>
    /// <param name="endPoint">The endpoint which defines the expected client version.</param>
    /// <param name="gameContext">The game context.</param>
    /// <param name="port">The UDP port on which the listener should listen.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    public KcpGameServerListener(GameServerEndpoint endPoint, IGameServerContext gameContext, int port, ILoggerFactory loggerFactory)
    {
        this._endPoint = endPoint;
        this._gameContext = gameContext;
        this._port = port;
        this._loggerFactory = loggerFactory;
        this._logger = loggerFactory.CreateLogger<KcpGameServerListener>();
    }

    /// <inheritdoc />
    public event AsyncEventHandler<PlayerConnectedEventArgs>? PlayerConnected;

    private INetworkEncryptionFactoryPlugIn? EncryptionFactoryPlugIn { get; set; }

    private ClientVersion ClientVersion => new(this._endPoint.Client!.Season, this._endPoint.Client.Episode, this._endPoint.Client.Language);

    /// <inheritdoc />
    public async ValueTask StartAsync()
    {
        if (this._listener is not null)
        {
            return;
        }

        this.EncryptionFactoryPlugIn = this._gameContext.PlugInManager.GetStrategy<ClientVersion, INetworkEncryptionFactoryPlugIn>(this.ClientVersion)
                                       ?? this._gameContext.PlugInManager.GetStrategy<ClientVersion, INetworkEncryptionFactoryPlugIn>(default);
        if (this.EncryptionFactoryPlugIn is null)
        {
            this._logger.LogWarning("No network encryption plugin for version {ClientVersion} available. It falls back to default encryption.", this.ClientVersion);
        }

        this._listener = new KcpUdpListener(this._port);
        this._listener.SessionAccepted += this.OnSessionAcceptedAsync;
        this._listener.Start();
        this._logger.LogInformation("KCP listener started on UDP port {Port}.", this._listener.Port);
        await ValueTask.CompletedTask.ConfigureAwait(false);
    }

    /// <inheritdoc />
    public void Stop()
    {
        this._listener?.Dispose();
        this._listener = null;
        this.EncryptionFactoryPlugIn = null;
        this._logger.LogInformation("KCP listener stopped.");
    }

    private async Task OnSessionAcceptedAsync(KcpSession session)
    {
        try
        {
            var maximumPlayers = this._gameContext.ServerConfiguration.MaximumPlayers;
            if (this._gameContext.WaitingForLoginCount >= maximumPlayers)
            {
                this._logger.LogDebug("KCP session of {RemoteEndPoint} refused, because the maximum number of waiting connections is reached.", session.RemoteEndPoint);
                await session.DisposeAsync().ConfigureAwait(false);
                return;
            }

            var connection = new Connection(
                session,
                this.CreateDecryptor(session.Input),
                this.CreateEncryptor(session.Output),
                this._loggerFactory.CreateLogger<Connection>(),
                session.RemoteEndPoint,
                session.LocalEndPoint);
            var remotePlayer = new RemotePlayer(this._gameContext, connection, this.ClientVersion);
            if (this.PlayerConnected is { } handler)
            {
                await handler(new PlayerConnectedEventArgs(remotePlayer)).ConfigureAwait(false);
            }
            else
            {
                this._logger.LogError("Event {EventName} was not handled.", nameof(this.PlayerConnected));
            }

            _ = Task.Run(connection.BeginReceiveAsync);
        }
        catch (Exception ex)
        {
            this._logger.LogError(ex, "Unexpected error while accepting a KCP session.");
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private IPipelinedEncryptor? CreateEncryptor(PipeWriter writer)
    {
        return this.EncryptionFactoryPlugIn is { } plugin
            ? plugin.CreateEncryptor(writer, DataDirection.ServerToClient)
            : new PipelinedEncryptor(writer);
    }

    private IPipelinedDecryptor? CreateDecryptor(PipeReader reader)
    {
        return this.EncryptionFactoryPlugIn is { } plugin
            ? plugin.CreateDecryptor(reader, DataDirection.ClientToServer)
            : new PipelinedDecryptor(reader);
    }
}
