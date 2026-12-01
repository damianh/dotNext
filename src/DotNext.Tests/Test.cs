using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;

namespace DotNext;

using static Buffers.Memory;

[ExcludeFromCodeCoverage]
public abstract class Test : Assert
{
    protected const string Alphabet = "abcdefghijklmnopqrstuvwxyz";
    protected const string AlphabetUpperCase = "ABCDEFGHIJKLMNOPQRSTUVWXY";
    protected const string Numbers = "0123456789";
    
    private protected static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    private protected static byte[] RandomBytes(int size)
    {
        var result = new byte[size];
        Random.Shared.NextBytes(result);
        
        return result;
    }

    private protected static CancellationToken TestToken => TestContext.Current.CancellationToken;

    private static IEnumerable<ReadOnlyMemory<T>> Split<T>(ReadOnlyMemory<T> memory, int chunkSize)
    {
        var startIndex = 0;
        var length = Math.Min(chunkSize, memory.Length);

        do
        {
            yield return memory.Slice(startIndex, length);
            startIndex += chunkSize;
            length = Math.Min(memory.Length - startIndex, chunkSize);
        }
        while (startIndex < memory.Length);
    }

    private protected static ReadOnlySequence<T> ToReadOnlySequence<T>(ReadOnlyMemory<T> memory, int chunkSize)
        => Split(memory, chunkSize).Concat();

    private protected static Action<T> Equal<T>(T expected) => actual => Equal(expected, actual);

    private protected static Action<T> Same<T>(T expected)
        where T : class
        => actual => Same(expected, actual);

    private protected static Task<TException> ThrowsAsync<TException>(Task task)
        where TException : Exception
        => ThrowsAsync<TException>(Func<Task>.Constant(task));

    private protected static Task<TException> ThrowsAnyAsync<TException>(Task task)
        where TException : Exception
        => ThrowsAnyAsync<TException>(Func<Task>.Constant(task));
    
    protected static TResult InvokeAsThread<TResult>(Func<TResult> func, [CallerMemberName] string threadName = "")
    {
        var state = new State<TResult>(func);

        var thread = new Thread(Start)
        {
            IsBackground = true,
            Name = threadName,
        };
        
        thread.UnsafeStart(state);
        True(thread.Join(DefaultTimeout));
        return state.Result;

        static void Start(object state)
        {
            var tuple = (State<TResult>)state;
            tuple.Invoke();
        }
    }
    
    private sealed class State<T>(Func<T> func)
    {
        internal T Result;

        internal void Invoke() => Result = func();
    }

    public static string GetTempPath()
    {
        var root = Path.Combine(Path.GetTempPath(), "dotnext.test");
        if (!Directory.Exists(root))
            Directory.CreateDirectory(root);

        return Path.Combine(root, Path.GetRandomFileName());
    }

    private protected static int AllocatePort()
    {
        Span<int> ports = stackalloc int[1];
        AllocatePorts(ports);
        return ports[0];
    }

    private protected static void AllocatePorts(out int port1, out int port2)
    {
        Span<int> ports = stackalloc int[2];
        AllocatePorts(ports);
        port1 = ports[0];
        port2 = ports[1];
    }

    private protected static void AllocatePorts(out int port1, out int port2, out int port3)
    {
        Span<int> ports = stackalloc int[3];
        AllocatePorts(ports);
        port1 = ports[0];
        port2 = ports[1];
        port3 = ports[2];
    }

    private static void AllocatePorts(Span<int> ports)
    {
        var sockets = new List<Socket>(ports.Length * 2);
        try
        {
            for (var i = 0; i < ports.Length;)
            {
                var v4 = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                v4.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                var port = ((IPEndPoint)v4.LocalEndPoint!).Port;

                if (Socket.OSSupportsIPv6)
                {
                    var v6 = new Socket(AddressFamily.InterNetworkV6, SocketType.Stream, ProtocolType.Tcp);
                    try
                    {
                        v6.Bind(new IPEndPoint(IPAddress.IPv6Loopback, port));
                    }
                    catch (SocketException)
                    {
                        v6.Dispose();
                        sockets.Add(v4);
                        continue;
                    }

                    sockets.Add(v6);
                }

                sockets.Add(v4);
                ports[i++] = port;
            }
        }
        finally
        {
            foreach (var socket in sockets)
                socket.Dispose();
        }
    }
}