using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http.Features;
using Ocean.Core;

namespace Ocean.Service.Net;

/// <summary>
/// Kestrel transport for <see cref="NetworkCompat"/>'s classic mode: a blocking accept loop on its own thread and,
/// per connection, a <see cref="ClassicSocketStream"/> (blocking receive and send on two threads) exposed to Kestrel
/// as pipes (see <see cref="ClassicConnection"/>). No overlapped I/O anywhere, so a network add-on that completes it
/// twice has nothing to break. TLS and HTTP above it are Kestrel's own code.
/// </summary>
public sealed class ClassicTransportFactory : IConnectionListenerFactory
{
    private readonly ILogger<ClassicTransportFactory> _log;

    public ClassicTransportFactory(ILogger<ClassicTransportFactory> log) { _log = log; }

    public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken ct = default)
    {
        if (endpoint is not IPEndPoint ip) throw new NotSupportedException($"Endpoint {endpoint} is not supported");
        var socket = BaseSockets.Create(ip.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            if (ip.Address.Equals(IPAddress.IPv6Any)) socket.DualMode = true;
            socket.Bind(ip);
            socket.Listen(512);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
        _log.LogInformation("listening on {Endpoint} (classic networking: blocking sockets on threads)", socket.LocalEndPoint);
        return new ValueTask<IConnectionListener>(new Listener(socket, _log));
    }

    private sealed class Listener : IConnectionListener
    {
        private readonly Socket _socket;
        private readonly ILogger _log;
        private readonly Channel<Socket> _accepted = Channel.CreateUnbounded<Socket>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

        public Listener(Socket socket, ILogger log)
        {
            _socket = socket;
            _log = log;
            new Thread(AcceptLoop, 256 * 1024) { IsBackground = true, Name = "ocean-accept" }.Start();
        }

        public EndPoint EndPoint => _socket.LocalEndPoint!;

        private void AcceptLoop()
        {
            while (true)
            {
                Socket client;
                try { client = _socket.Accept(); }
                catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted or SocketError.TimedOut)
                {
                    continue; // a client gave up before we got to it: keep listening
                }
                catch { break; } // the listener was closed
                if (!_accepted.Writer.TryWrite(client)) { client.Dispose(); break; }
            }
            _accepted.Writer.TryComplete();
        }

        public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken ct = default)
        {
            try
            {
                var socket = await _accepted.Reader.ReadAsync(ct);
                var connection = new ClassicConnection(socket, _log);
                connection.Start();
                return connection;
            }
            catch (ChannelClosedException) { return null; }
            catch (OperationCanceledException) { return null; }
        }

        public ValueTask UnbindAsync(CancellationToken ct = default)
        {
            try { _socket.Close(); } catch { }
            return default;
        }

        public ValueTask DisposeAsync()
        {
            try { _socket.Close(); } catch { }
            while (_accepted.Reader.TryRead(out var s)) s.Dispose();
            return default;
        }
    }
}

/// <summary>
/// One classic connection, wired to Kestrel the way Kestrel's own socket transport is: two pipes, and two loops that
/// move bytes between them and the <see cref="ClassicSocketStream"/>.
/// <para>
/// The point is how a lost connection reaches Kestrel. Kestrel expects a transport's output never to throw: a flush
/// that throws is logged ("Unexpected exception in TimingPipeFlusher.FlushAsync") and then treated as a success. So
/// when this used to hand Kestrel a pipe writer straight on the stream, a peer that went away in the middle of a long
/// response (a video, the app's event feed) left the response being written for ever: each write "succeeded", nothing
/// told the request it was aborted, and the TLS layer kept every unsent byte. That was thousands of errors a second
/// and memory growing by gigabytes until the service stopped answering.
/// </para>
/// <para>
/// Now a lost connection does what it does on Kestrel's own transport: the output pipe completes (Kestrel's flushes
/// report "completed" and never throw, and what it still writes is dropped, not kept) and
/// <see cref="ConnectionClosed"/> fires, which aborts the request, so the response stops at once. Both pipes are
/// bounded, so a slow peer holds the writer back instead of piling bytes up.
/// </para>
/// </summary>
internal sealed class ClassicConnection : ConnectionContext,
    IConnectionIdFeature, IConnectionTransportFeature, IConnectionItemsFeature, IConnectionLifetimeFeature, IConnectionEndPointFeature
{
    // Kestrel's own socket transport sizes: receiving pauses at 1 MB Kestrel hasn't read yet, Kestrel's writing at 64 KB
    // not yet handed to the stream (which queues about 1 MB more on its way to the network)
    private const long InputPause = 1024 * 1024;
    private const long OutputPause = 64 * 1024;
    private const int ReceiveSize = 16 * 1024;
    /// <summary>Once Kestrel is done, how long the end of the last response may take to leave; a peer taking none of it is cut off.</summary>
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(10);

    private static long _nextId;
    private readonly ClassicSocketStream _stream;
    private readonly ILogger _log;
    /// <summary>Kestrel's ends. (<see cref="Transport"/> itself is swapped by the TLS layer; these stay ours to complete.)</summary>
    private readonly IDuplexPipe _transport;
    /// <summary>Our ends: Input is what Kestrel wrote (to send), Output is what arrived (for Kestrel to read).</summary>
    private readonly IDuplexPipe _application;
    private readonly CancellationTokenSource _closed = new();
    private readonly CancellationTokenSource _aborted = new();
    private readonly ConcurrentDictionary<object, object?> _items = new();
    private Task _receiving = Task.CompletedTask;
    private Task _sending = Task.CompletedTask;
    private int _closedFired;
    private int _disposed;

    public ClassicConnection(Socket socket, ILogger log)
    {
        try { socket.NoDelay = true; } catch { }
        _log = log;
        _stream = new ClassicSocketStream(socket);
        ConnectionId = "classic-" + Interlocked.Increment(ref _nextId).ToString("x");
        LocalEndPoint = _stream.LocalEndPoint;
        RemoteEndPoint = _stream.RemoteEndPoint;
        var input = new Pipe(new PipeOptions(pauseWriterThreshold: InputPause, resumeWriterThreshold: InputPause / 2,
            readerScheduler: PipeScheduler.ThreadPool, writerScheduler: PipeScheduler.ThreadPool, useSynchronizationContext: false));
        var output = new Pipe(new PipeOptions(pauseWriterThreshold: OutputPause, resumeWriterThreshold: OutputPause / 2,
            readerScheduler: PipeScheduler.ThreadPool, writerScheduler: PipeScheduler.ThreadPool, useSynchronizationContext: false));
        _transport = new DuplexPipe(input.Reader, output.Writer);
        _application = new DuplexPipe(output.Reader, input.Writer);
        Transport = _transport;
        Features.Set<IConnectionIdFeature>(this);
        Features.Set<IConnectionTransportFeature>(this);
        Features.Set<IConnectionItemsFeature>(this);
        Features.Set<IConnectionLifetimeFeature>(this);
        Features.Set<IConnectionEndPointFeature>(this);
    }

    public override string ConnectionId { get; set; }
    public override IFeatureCollection Features { get; } = new FeatureCollection();
    public override IDictionary<object, object?> Items { get => _items; set => throw new NotSupportedException(); }
    public override IDuplexPipe Transport { get; set; }
    public override CancellationToken ConnectionClosed { get => _closed.Token; set { } }

    /// <summary>Starts moving bytes between the socket and Kestrel's pipes.</summary>
    public void Start()
    {
        _receiving = ReceiveAsync();
        _sending = SendAsync();
    }

    /// <summary>What arrives, to Kestrel. Ends (and fires <see cref="ConnectionClosed"/>) when the peer stops sending or the connection is lost.</summary>
    private async Task ReceiveAsync()
    {
        var writer = _application.Output;
        Exception? error = null;
        try
        {
            while (true)
            {
                var n = await _stream.ReadAsync(writer.GetMemory(ReceiveSize), _aborted.Token).ConfigureAwait(false);
                if (n == 0) break; // the peer finished sending
                writer.Advance(n);
                var result = await writer.FlushAsync().ConfigureAwait(false); // waits while Kestrel is behind
                if (result.IsCompleted || result.IsCanceled) break;           // Kestrel is done reading, or we were aborted
            }
        }
        catch (Exception ex) when (!_aborted.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
        {
            error = new ConnectionResetException(ex.Message, ex); // what Kestrel's own transport reports for a lost connection
        }
        catch { } // aborted or disposed: that was the reason, not the peer
        try { await writer.CompleteAsync(error).ConfigureAwait(false); } catch { }
        FireClosed();
    }

    /// <summary>What Kestrel writes, to the socket. A lost connection completes the output and fires <see cref="ConnectionClosed"/> (see the class notes).</summary>
    private async Task SendAsync()
    {
        var reader = _application.Input;
        var lost = false;
        try
        {
            while (true)
            {
                var result = await reader.ReadAsync().ConfigureAwait(false);
                if (result.IsCanceled) break; // aborted
                var buffer = result.Buffer;
                try
                {
                    foreach (var segment in buffer)
                        await _stream.WriteAsync(segment, _aborted.Token).ConfigureAwait(false); // waits while the peer is behind
                }
                finally { reader.AdvanceTo(buffer.End); }
                if (result.IsCompleted) break; // Kestrel is done with this connection
            }
        }
        catch (Exception ex)
        {
            lost = true;
            if (!_aborted.IsCancellationRequested) _log.LogDebug("{Connection}: connection lost while sending: {Msg}", ConnectionId, ex.Message);
        }
        // Completed without the error on purpose: with it, Kestrel's next flush would throw it.
        try { await reader.CompleteAsync().ConfigureAwait(false); } catch { }
        if (lost) AbortCore(); // the receiving side ends too, and the request hears it
        else _stream.Dispose(); // what Kestrel wrote is queued: the stream sends it, then shuts down and closes the socket
    }

    /// <summary>Closes the socket at once and stops both loops; fires <see cref="ConnectionClosed"/>.</summary>
    private void AbortCore()
    {
        try { _aborted.Cancel(); } catch { }
        _stream.Abort();
        _application.Input.CancelPendingRead();   // the send loop stops
        _application.Output.CancelPendingFlush(); // the receive loop stops waiting for Kestrel
        FireClosed();
    }

    /// <summary>Fires <see cref="ConnectionClosed"/> once, off this thread: its callbacks abort the request, which runs app code.</summary>
    private void FireClosed()
    {
        if (Interlocked.Exchange(ref _closedFired, 1) == 1) return;
        ThreadPool.UnsafeQueueUserWorkItem(static c => { try { c._closed.Cancel(); } catch { } }, this, preferLocal: false);
    }

    public override void Abort(ConnectionAbortedException abortReason) => AbortCore();

    public override void Abort() => Abort(new ConnectionAbortedException("The connection was aborted by the server."));

    public override async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        // Kestrel completes its ends itself; again here in case it did not
        try { _transport.Input.Complete(); } catch { }
        try { _transport.Output.Complete(); } catch { }
        // the end of the last response still goes out, but a peer that takes none of it doesn't hold the connection open
        try { await _sending.WaitAsync(DrainTimeout).ConfigureAwait(false); }
        catch (TimeoutException) { AbortCore(); }
        await _sending.ConfigureAwait(false);
        _stream.Dispose(); // (the send loop did it already; makes sure the receiving side ends)
        await _receiving.ConfigureAwait(false);
        FireClosed();
    }

    private sealed class DuplexPipe : IDuplexPipe
    {
        public DuplexPipe(PipeReader input, PipeWriter output) { Input = input; Output = output; }
        public PipeReader Input { get; }
        public PipeWriter Output { get; }
    }
}
