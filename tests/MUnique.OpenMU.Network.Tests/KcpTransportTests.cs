// <copyright file="KcpTransportTests.cs" company="MUnique">
// Licensed under the MIT License. See LICENSE file in the project root for full license information.
// </copyright>

namespace MUnique.OpenMU.Network.Tests;

using System.Buffers;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using Microsoft.Extensions.Logging.Abstractions;
using MUnique.OpenMU.Network.Kcp;
using NUnit.Framework;

/// <summary>
/// Tests for the experimental KCP transport.
/// </summary>
[TestFixture]
public class KcpTransportTests
{
    /// <summary>
    /// Verifies that a KCP session transports a byte stream in both directions.
    /// </summary>
    [Test]
    public async Task TransfersDataInBothDirectionsAsync()
    {
        await using var listener = new KcpUdpListener(0);
        var acceptedSession = new TaskCompletionSource<KcpSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.SessionAccepted += session =>
        {
            acceptedSession.TrySetResult(session);
            return Task.CompletedTask;
        };
        listener.Start();

        using var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        clientSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientSession = new KcpSession(
            clientSocket,
            new IPEndPoint(IPAddress.Loopback, listener.Port),
            clientSocket.LocalEndPoint!,
            conversationId: 42);

        using var clientReceiveCts = new CancellationTokenSource();
        var clientReceiveTask = Task.Run(() => ReceiveClientDatagramsAsync(clientSocket, clientSession, clientReceiveCts.Token));

        try
        {
            await clientSession.Output.WriteAsync(new byte[] { 1, 2, 3 }).ConfigureAwait(false);
            await clientSession.Output.FlushAsync().ConfigureAwait(false);

            var serverSession = await acceptedSession.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            var serverReceived = await ReadExactlyAsync(serverSession.Input, 3, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(serverReceived, Is.EqualTo(new byte[] { 1, 2, 3 }));

            await serverSession.Output.WriteAsync(new byte[] { 4, 5, 6 }).ConfigureAwait(false);
            await serverSession.Output.FlushAsync().ConfigureAwait(false);

            var clientReceived = await ReadExactlyAsync(clientSession.Input, 3, TimeSpan.FromSeconds(10)).ConfigureAwait(false);
            Assert.That(clientReceived, Is.EqualTo(new byte[] { 4, 5, 6 }));
        }
        finally
        {
            await clientReceiveCts.CancelAsync().ConfigureAwait(false);
            try
            {
                await clientReceiveTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when the test finishes.
            }
        }
    }

    /// <summary>
    /// Verifies that the regular connection framing works on top of a KCP session.
    /// </summary>
    [Test]
    public async Task ConnectionReceivesPacketOverKcpAsync()
    {
        await using var listener = new KcpUdpListener(0);
        var acceptedSession = new TaskCompletionSource<KcpSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        listener.SessionAccepted += session =>
        {
            acceptedSession.TrySetResult(session);
            return Task.CompletedTask;
        };
        listener.Start();

        using var clientSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        clientSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var clientSession = new KcpSession(
            clientSocket,
            new IPEndPoint(IPAddress.Loopback, listener.Port),
            clientSocket.LocalEndPoint!,
            conversationId: 43);

        var packetReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        // C1 header with a little-endian total length of 4 bytes (including the header).
        await clientSession.Output.WriteAsync(new byte[] { 0xC1, 0x04, 0x00, 0x00 }).ConfigureAwait(false);
        await clientSession.Output.FlushAsync().ConfigureAwait(false);

        var serverSession = await acceptedSession.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        using var connection = new Connection(
            serverSession,
            null,
            null,
            NullLogger<Connection>.Instance,
            serverSession.RemoteEndPoint,
            serverSession.LocalEndPoint);
        connection.PacketReceived += packet =>
        {
            packetReceived.TrySetResult(packet.ToArray());
            return ValueTask.CompletedTask;
        };
        _ = Task.Run(connection.BeginReceiveAsync);

        var received = await packetReceived.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
        Assert.That(received, Is.EqualTo(new byte[] { 0xC1, 0x04, 0x00, 0x00 }));
    }

    private static async Task ReceiveClientDatagramsAsync(Socket socket, KcpSession session, CancellationToken cancellationToken)
    {
        var buffer = new byte[64 * 1024];
        var anyEndPoint = new IPEndPoint(IPAddress.Any, 0);
        while (!cancellationToken.IsCancellationRequested)
        {
            var result = await socket.ReceiveFromAsync(buffer, SocketFlags.None, anyEndPoint, cancellationToken).ConfigureAwait(false);
            await session.InputAsync(buffer.AsMemory(0, result.ReceivedBytes)).ConfigureAwait(false);
        }
    }

    private static async Task<byte[]> ReadExactlyAsync(PipeReader reader, int count, TimeSpan timeout)
    {
        using var timeoutCts = new CancellationTokenSource(timeout);
        var result = new byte[count];
        var offset = 0;
        while (offset < count)
        {
            var readResult = await reader.ReadAsync(timeoutCts.Token).ConfigureAwait(false);
            var buffer = readResult.Buffer;
            var toCopy = Math.Min(count - offset, (int)buffer.Length);
            buffer.Slice(0, toCopy).CopyTo(result.AsSpan(offset));
            offset += toCopy;
            reader.AdvanceTo(buffer.GetPosition(toCopy));
            if (readResult.IsCompleted && offset < count)
            {
                break;
            }
        }

        return result;
    }
}
