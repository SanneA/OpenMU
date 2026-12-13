// <copyright file="KcpUdpListener.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Network.Kcp;

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Threading;
using System.Net.Sockets;

/// <summary>
/// A UDP listener which creates a <see cref="KcpSession"/> for every remote endpoint
/// which sends a valid KCP segment.
/// </summary>
/// <remarks>
/// This is an experimental transport. It does not perform a handshake or any
/// authentication by itself, so a session should only be accepted when the
/// client has authenticated through the normal login flow.
/// </remarks>
public sealed class KcpUdpListener : IDisposable, IAsyncDisposable
{
    private const int MaximumSessions = 10000;
    private const int MaximumDatagramSize = 64 * 1024;

    private readonly Socket _socket;
    private readonly ConcurrentDictionary<EndPoint, KcpSession> _sessions = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private Task? _receiveTask;
    private bool _disposed;

    /// <summary>
    /// Initializes a new instance of the <see cref="KcpUdpListener"/> class.
    /// </summary>
    /// <param name="port">The UDP port to listen on. Use 0 to bind an ephemeral port.</param>
    public KcpUdpListener(int port)
    {
        this._socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        this._socket.Bind(new IPEndPoint(IPAddress.Any, port));
    }

    /// <summary>
    /// Occurs when a new session was created from the first datagram of a remote endpoint.
    /// </summary>
    public event Func<KcpSession, Task>? SessionAccepted;

    /// <summary>
    /// Starts receiving datagrams. Call this after subscribing to <see cref="SessionAccepted"/>.
    /// </summary>
    public void Start()
    {
        this._receiveTask ??= Task.Run(this.ReceiveLoopAsync);
    }

    /// <summary>
    /// Gets the port on which the listener is bound.
    /// </summary>
    public int Port => ((IPEndPoint)this._socket.LocalEndPoint!).Port;

    /// <summary>
    /// Gets the number of active sessions.
    /// </summary>
    public int SessionCount => this._sessions.Count;

    /// <inheritdoc />
    public void Dispose()
    {
        if (this._disposed)
        {
            return;
        }

        this._disposed = true;
        this._disposeCts.Cancel();
        this._socket.Dispose();
        foreach (var session in this._sessions.Values)
        {
            session.Dispose();
        }

        this._sessions.Clear();
        this._disposeCts.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        this.Dispose();
        try
        {
            if (this._receiveTask is { } receiveTask)
            {
                await receiveTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            // The receive loop is expected to end when the socket is closed.
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[MaximumDatagramSize];
        var anyEndPoint = new IPEndPoint(IPAddress.Any, 0);
        while (!this._disposeCts.IsCancellationRequested)
        {
            SocketReceiveFromResult result;
            try
            {
                result = await this._socket.ReceiveFromAsync(buffer, SocketFlags.None, anyEndPoint, this._disposeCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            try
            {
                if (result.ReceivedBytes < Kcp.OVERHEAD
                    || buffer[4] is < Kcp.CMD_PUSH or > Kcp.CMD_WINS)
                {
                    continue;
                }

                if (!this._sessions.TryGetValue(result.RemoteEndPoint, out var session))
                {
                    if (this._sessions.Count >= MaximumSessions)
                    {
                        continue;
                    }

                    var conversationId = BinaryPrimitives.ReadUInt32LittleEndian(buffer);
                    session = new KcpSession(this._socket, result.RemoteEndPoint, this._socket.LocalEndPoint!, conversationId);
                    session.Closed += this.OnSessionClosed;
                    if (!this._sessions.TryAdd(result.RemoteEndPoint, session))
                    {
                        await session.DisposeAsync().ConfigureAwait(false);
                        continue;
                    }

                    _ = this.RaiseSessionAcceptedAsync(session);
                }

                await session.InputAsync(buffer.AsMemory(0, result.ReceivedBytes)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // A malformed datagram must not stop the listener for all clients.
            }
        }
    }

    private async Task RaiseSessionAcceptedAsync(KcpSession session)
    {
        try
        {
            if (this.SessionAccepted is { } handler)
            {
                await handler(session).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
            await session.DisposeAsync().ConfigureAwait(false);
        }
    }

    private void OnSessionClosed(KcpSession session)
    {
        if (this._sessions.TryGetValue(session.RemoteEndPoint, out var current)
            && ReferenceEquals(current, session))
        {
            ((ICollection<KeyValuePair<EndPoint, KcpSession>>)this._sessions).Remove(new KeyValuePair<EndPoint, KcpSession>(session.RemoteEndPoint, session));
        }
    }
}
