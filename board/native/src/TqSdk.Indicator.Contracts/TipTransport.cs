using System.IO.Pipes;
using System.Net.Sockets;

namespace TqSdk.Indicator.Contracts;

public enum TipTransportKind
{
    UnixDomainSocket,
    NamedPipe,
}

public sealed record TipEndpoint(TipTransportKind Kind, string Address)
{
    public static TipEndpoint CreateDefault(string prefix = "tqsdk-indicator-host")
    {
        if (OperatingSystem.IsWindows())
        {
            return new TipEndpoint(
                TipTransportKind.NamedPipe,
                $"{prefix}.{Environment.ProcessId}.{Guid.NewGuid():N}");
        }
        return new TipEndpoint(
            TipTransportKind.UnixDomainSocket,
            Path.Combine(
                Path.GetTempPath(),
                $"{prefix}-{Environment.ProcessId}-{Guid.NewGuid():N}.sock"));
    }

    public static TipEndpoint Parse(string transport, string address) =>
        transport.ToLowerInvariant() switch
        {
            "unix" or "uds" => new TipEndpoint(TipTransportKind.UnixDomainSocket, address),
            "pipe" or "named-pipe" => new TipEndpoint(TipTransportKind.NamedPipe, address),
            _ => throw new ArgumentException($"unknown transport {transport}"),
        };

    public string TransportName => Kind switch
    {
        TipTransportKind.UnixDomainSocket => "unix",
        TipTransportKind.NamedPipe => "pipe",
        _ => throw new ArgumentOutOfRangeException(),
    };

    public override string ToString() => $"{TransportName}:{Address}";
}

public sealed class TipConnection : IAsyncDisposable
{
    public TipConnection(Stream stream)
    {
        Stream = stream;
    }

    public Stream Stream { get; }

    public async ValueTask DisposeAsync()
    {
        await Stream.DisposeAsync().ConfigureAwait(false);
    }
}

public interface ITipListener : IAsyncDisposable
{
    TipEndpoint Endpoint { get; }
    Task<TipConnection> AcceptAsync(CancellationToken cancellationToken);
}

public static class TipTransport
{
    public static ITipListener Listen(TipEndpoint endpoint) =>
        endpoint.Kind switch
        {
            TipTransportKind.UnixDomainSocket => new UnixSocketListener(endpoint),
            TipTransportKind.NamedPipe => new NamedPipeListener(endpoint),
            _ => throw new ArgumentOutOfRangeException(nameof(endpoint)),
        };

    public static async Task<TipConnection> ConnectAsync(
        TipEndpoint endpoint,
        CancellationToken cancellationToken = default)
    {
        switch (endpoint.Kind)
        {
            case TipTransportKind.UnixDomainSocket:
                {
                    if (!Socket.OSSupportsUnixDomainSockets)
                    {
                        throw new PlatformNotSupportedException(
                            "Unix domain sockets are not supported on this platform");
                    }
                    var socket = new Socket(
                        AddressFamily.Unix,
                        SocketType.Stream,
                        ProtocolType.Unspecified);
                    try
                    {
                        await socket.ConnectAsync(
                            new UnixDomainSocketEndPoint(endpoint.Address),
                            cancellationToken).ConfigureAwait(false);
                        return new TipConnection(new NetworkStream(socket, ownsSocket: true));
                    }
                    catch
                    {
                        socket.Dispose();
                        throw;
                    }
                }
            case TipTransportKind.NamedPipe:
                {
                    var client = new NamedPipeClientStream(
                        ".",
                        endpoint.Address,
                        PipeDirection.InOut,
                        PipeOptions.Asynchronous);
                    try
                    {
                        await client.ConnectAsync(cancellationToken).ConfigureAwait(false);
                        return new TipConnection(client);
                    }
                    catch
                    {
                        client.Dispose();
                        throw;
                    }
                }
            default:
                throw new ArgumentOutOfRangeException(nameof(endpoint));
        }
    }

    private sealed class UnixSocketListener : ITipListener
    {
        private readonly Socket _listener;
        private readonly string _path;
        private bool _disposed;

        public UnixSocketListener(TipEndpoint endpoint)
        {
            if (!Socket.OSSupportsUnixDomainSockets)
            {
                throw new PlatformNotSupportedException(
                    "Unix domain sockets are not supported on this platform");
            }
            Endpoint = endpoint;
            _path = endpoint.Address;
            var directory = Path.GetDirectoryName(_path);
            if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
            if (File.Exists(_path)) File.Delete(_path);
            _listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            _listener.Bind(new UnixDomainSocketEndPoint(_path));
            if (!OperatingSystem.IsWindows())
            {
                try
                {
                    File.SetUnixFileMode(
                        _path,
                        UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                    // The token handshake remains the primary authentication.
                }
            }
            _listener.Listen(1);
        }

        public TipEndpoint Endpoint { get; }

        public async Task<TipConnection> AcceptAsync(CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var socket = await _listener.AcceptAsync(cancellationToken).ConfigureAwait(false);
            return new TipConnection(new NetworkStream(socket, ownsSocket: true));
        }

        public ValueTask DisposeAsync()
        {
            if (_disposed) return ValueTask.CompletedTask;
            _disposed = true;
            _listener.Dispose();
            try
            {
                if (File.Exists(_path)) File.Delete(_path);
            }
            catch
            {
                // Best effort.
            }
            return ValueTask.CompletedTask;
        }
    }

    private sealed class NamedPipeListener : ITipListener
    {
        public NamedPipeListener(TipEndpoint endpoint)
        {
            Endpoint = endpoint;
        }

        public TipEndpoint Endpoint { get; }

        public async Task<TipConnection> AcceptAsync(CancellationToken cancellationToken)
        {
            var server = new NamedPipeServerStream(
                Endpoint.Address,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly,
                64 * 1024,
                64 * 1024);
            try
            {
                await server.WaitForConnectionAsync(cancellationToken).ConfigureAwait(false);
                return new TipConnection(server);
            }
            catch
            {
                await server.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
