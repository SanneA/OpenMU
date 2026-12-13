// <copyright file="KcpSession.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Network.Kcp;

using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Threading;
using System.Net.Sockets;

/// <summary>
/// A duplex pipe which transports a byte stream over a reliable KCP session.
/// </summary>
/// <remarks>
/// KCP works on messages, while the game protocol is a byte stream. The session
/// therefore writes every received KCP message into an input pipe and sends every
/// chunk read from its output pipe as a KCP message. KCP preserves the ordering,
/// so the receiver sees the same byte stream as with TCP.
/// </remarks>
public sealed class KcpSession : IDuplexPipe, IAsyncDisposable, IDisposable
{
    private const int UpdateIntervalMilliseconds = 10;
    private const int MaximumDatagramSize = 64 * 1024;
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(5);

    private readonly Kcp _kcp;
    private readonly Socket _socket;
    private readonly EndPoint _remoteEndPoint;
    private readonly EndPoint _localEndPoint;
    private readonly Pipe _inputPipe = new(new PipeOptions(useSynchronizationContext: false));
    private readonly Pipe _outputPipe = new(new PipeOptions(useSynchronizationContext: false));
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly SemaphoreSlim _kcpLock = new(1, 1);
    private readonly Task _sendTask;
    private readonly Task _updateTask;
    private long _lastReceivedTimestamp;
    private bool _closed;

    /// <summary>
    /// Initializes a new instance of the <see cref="KcpSession"/> class.
    /// </summary>
    /// <param name="socket">The UDP socket which is used for sending.</param>
    /// <param name="remoteEndPoint">The remote endpoint of the session.</param>
    /// <param name="localEndPoint">The local endpoint of the socket.</param>
    /// <param name="conversationId">The KCP conversation id.</param>
    public KcpSession(Socket socket, EndPoint remoteEndPoint, EndPoint localEndPoint, uint conversationId)
    {
        this._socket = socket;
        this._remoteEndPoint = remoteEndPoint;
        this._localEndPoint = localEndPoint;
        this._kcp = new Kcp(conversationId, this.SendDatagram);
        this._kcp.SetNoDelay(1, UpdateIntervalMilliseconds, 2, true);
        this._kcp.SetWindowSize(256, 256);
        this._kcp.SetMtu(Kcp.MTU_DEF);
        this._lastReceivedTimestamp = Environment.TickCount64;
        this._sendTask = Task.Run(this.SendLoopAsync);
        this._updateTask = Task.Run(this.UpdateLoopAsync);
    }

    /// <inheritdoc />
    public PipeReader Input => this._inputPipe.Reader;

    /// <inheritdoc />
    public PipeWriter Output => this._outputPipe.Writer;

    /// <summary>
    /// Gets the remote endpoint of this session.
    /// </summary>
    public EndPoint RemoteEndPoint => this._remoteEndPoint;

    /// <summary>
    /// Gets the local endpoint of this session.
    /// </summary>
    public EndPoint LocalEndPoint => this._localEndPoint;

    /// <summary>
    /// Gets a value indicating whether the session is still open.
    /// </summary>
    public bool IsAlive => !this._closed;

    /// <summary>
    /// Occurs when the session was closed, either by the peer, by an error or by a timeout.
    /// </summary>
    public event Action<KcpSession>? Closed;

    /// <summary>
    /// Feeds a received UDP datagram into the KCP state machine.
    /// </summary>
    /// <param name="datagram">The datagram.</param>
    /// <returns>The task.</returns>
    public async ValueTask InputAsync(ReadOnlyMemory<byte> datagram)
    {
        if (this._closed || datagram.Length is < Kcp.OVERHEAD or > MaximumDatagramSize)
        {
            return;
        }

        var buffer = ArrayPool<byte>.Shared.Rent(datagram.Length);
        try
        {
            datagram.CopyTo(buffer);
            await this._kcpLock.WaitAsync(this._disposeCts.Token).ConfigureAwait(false);
            try
            {
                this._lastReceivedTimestamp = Environment.TickCount64;
                this._kcp.Input(buffer, 0, datagram.Length);
                this._kcp.Update(Now);
                await this.DrainReceivedMessagesAsync().ConfigureAwait(false);
            }
            finally
            {
                this._kcpLock.Release();
            }
        }
        catch (OperationCanceledException)
        {
            // The session is being disposed.
        }
        catch (SocketException)
        {
            this.Close();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        this.Close();
        this._disposeCts.Dispose();
        this._kcpLock.Dispose();
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        this.Close();
        try
        {
            await Task.WhenAll(this._sendTask, this._updateTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // The tasks are expected to end when the session is closed.
        }

        this._disposeCts.Dispose();
        this._kcpLock.Dispose();
    }

    private static uint Now => (uint)Environment.TickCount64;

    private async Task SendLoopAsync()
    {
        var reader = this._outputPipe.Reader;
        try
        {
            while (!this._disposeCts.IsCancellationRequested)
            {
                var result = await reader.ReadAsync(this._disposeCts.Token).ConfigureAwait(false);
                var buffer = result.Buffer;
                if (!buffer.IsEmpty)
                {
                    await this._kcpLock.WaitAsync(this._disposeCts.Token).ConfigureAwait(false);
                    try
                    {
                        foreach (var segment in buffer)
                        {
                            var data = segment.ToArray();
                            this._kcp.Send(data, 0, data.Length);
                            this._kcp.Update(Now);
                            this._kcp.Flush();
                        }
                    }
                    finally
                    {
                        this._kcpLock.Release();
                    }
                }

                reader.AdvanceTo(buffer.End);
                if (result.IsCompleted)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The session is being disposed.
        }
        catch (Exception)
        {
            // A send error closes the session below.
        }
        finally
        {
            this.Close();
        }
    }

    private async Task UpdateLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(UpdateIntervalMilliseconds));
        try
        {
            while (await timer.WaitForNextTickAsync(this._disposeCts.Token).ConfigureAwait(false))
            {
                await this._kcpLock.WaitAsync(this._disposeCts.Token).ConfigureAwait(false);
                try
                {
                    this._kcp.Update(Now);
                    await this.DrainReceivedMessagesAsync().ConfigureAwait(false);
                    if (Environment.TickCount64 - this._lastReceivedTimestamp > IdleTimeout.TotalMilliseconds)
                    {
                        this.Close();
                        break;
                    }
                }
                finally
                {
                    this._kcpLock.Release();
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The session is being disposed.
        }
        catch (Exception)
        {
            // Any unexpected error closes the session below.
        }
        finally
        {
            this.Close();
        }
    }

    private async ValueTask DrainReceivedMessagesAsync()
    {
        while (true)
        {
            var size = this._kcp.PeekSize();
            if (size <= 0)
            {
                break;
            }

            var buffer = ArrayPool<byte>.Shared.Rent(size);
            try
            {
                var read = this._kcp.Receive(buffer, size);
                if (read <= 0)
                {
                    break;
                }

                this._inputPipe.Writer.Write(buffer.AsSpan(0, read));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        await this._inputPipe.Writer.FlushAsync(this._disposeCts.Token).ConfigureAwait(false);
    }

    private void SendDatagram(byte[] buffer, int size)
    {
        try
        {
            this._socket.SendTo(buffer, 0, size, SocketFlags.None, this._remoteEndPoint);
        }
        catch (SocketException)
        {
            this.Close();
        }
        catch (ObjectDisposedException)
        {
            this.Close();
        }
    }

    private void Close()
    {
        if (this._closed)
        {
            return;
        }

        this._closed = true;
        this._disposeCts.Cancel();
        this._outputPipe.Writer.Complete();
        this._inputPipe.Writer.Complete();
        this.Closed?.Invoke(this);
    }
}
