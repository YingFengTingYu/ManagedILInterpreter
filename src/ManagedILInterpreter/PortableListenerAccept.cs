using System;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace ManagedILInterpreter;

internal static class PortableListenerAccept
{
#if NETSTANDARD2_0
    private static readonly ConditionalWeakTable<TcpListener, SemaphoreSlim> AcceptGates = new();

    // netstandard2.0 has no cancellable Accept. Do not race an uncancellable Accept
    // with Task.Delay: a stray accept would take the next client's connection.
    public static async ValueTask<TcpClient> AcceptAsync(TcpListener listener, CancellationToken token)
    {
        Socket original = listener.Server;
        var gate = AcceptGates.GetValue(listener, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(original, listener.Server))
                    throw new SocketException((int)SocketError.OperationAborted);
                if (listener.Pending())
                    return await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                await Task.Delay(5, token).ConfigureAwait(false);
            }
        }
        finally { gate.Release(); }
    }
#else
    public static ValueTask<TcpClient> AcceptAsync(TcpListener listener, CancellationToken token) => listener.AcceptTcpClientAsync(token);
#endif
}
