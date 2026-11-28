using System.IO.Pipelines;
using System.Net;
using System.Threading.Channels;

using Microsoft.AspNetCore.Connections;
using Microsoft.AspNetCore.Http.Features;

namespace RTSharp.Daemon.Services.ForwardProxy;

/// <summary>
/// End point of the Kestrel listener that serves the intercepted HTTP requests
/// </summary>
public sealed class InterceptedEndPoint : EndPoint
{
    public static readonly InterceptedEndPoint Instance = new();

    private InterceptedEndPoint() { }

    public override string ToString() => "tracker-proxy-intercepted";
}

/// <summary>
/// Kestrel transport whose connections are the plain HTTP streams of intercepted CONNECTs, handed over by <see cref="RunAsync"/>
/// </summary>
public sealed class InterceptedTransport : IConnectionListenerFactory, IConnectionListener
{
    private readonly Channel<ConnectionContext> Pending = Channel.CreateUnbounded<ConnectionContext>();

    public EndPoint EndPoint => InterceptedEndPoint.Instance;

    public ValueTask<IConnectionListener> BindAsync(EndPoint EndPoint, CancellationToken CancellationToken = default) =>
        ValueTask.FromResult<IConnectionListener>(this);

    public async ValueTask<ConnectionContext?> AcceptAsync(CancellationToken CancellationToken = default)
    {
        try {
            return await Pending.Reader.ReadAsync(CancellationToken);
        } catch (ChannelClosedException) {
            return null;
        }
    }

    /// <summary>
    /// Serves the HTTP requests read from <paramref name="Stream"/> until the connection ends
    /// </summary>
    public async Task RunAsync(Stream Stream, ConnectTarget Target, EndPoint? LocalEndPoint, EndPoint? RemoteEndPoint)
    {
        var connection = new InterceptedConnection(Stream, Target, LocalEndPoint, RemoteEndPoint);
        if (!Pending.Writer.TryWrite(connection)) {
            await connection.DisposeAsync();
            return;
        }
        await connection.Completion;
    }

    public ValueTask UnbindAsync(CancellationToken CancellationToken = default)
    {
        Pending.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        Pending.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }

    private sealed record DuplexPipe(PipeReader Input, PipeWriter Output) : IDuplexPipe;

    private sealed class InterceptedConnection : ConnectionContext
    {
        private static long NextId;

        private readonly Stream Stream;
        private readonly CancellationTokenSource Closed = new();
        private readonly TaskCompletionSource Done = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Completion => Done.Task;

        public override string ConnectionId { get; set; }
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override IDictionary<object, object?> Items { get; set; } = new Dictionary<object, object?>();
        public override IDuplexPipe Transport { get; set; }
        public override CancellationToken ConnectionClosed { get => Closed.Token; set { } }

        public InterceptedConnection(Stream Stream, ConnectTarget Target, EndPoint? LocalEndPoint, EndPoint? RemoteEndPoint)
        {
            this.Stream = Stream;
            ConnectionId = "intercepted-" + Interlocked.Increment(ref NextId);
            Transport = new DuplexPipe(
                PipeReader.Create(Stream, new StreamPipeReaderOptions(leaveOpen: true)),
                PipeWriter.Create(Stream, new StreamPipeWriterOptions(leaveOpen: true)));
            this.LocalEndPoint = LocalEndPoint;
            this.RemoteEndPoint = RemoteEndPoint;
            Features.Set(Target);
        }

        public override void Abort(ConnectionAbortedException Reason)
        {
            Closed.Cancel();
            Stream.Dispose();
        }

        public override async ValueTask DisposeAsync()
        {
            await Transport.Input.CompleteAsync();
            await Transport.Output.CompleteAsync();
            await Stream.DisposeAsync();
            Closed.Cancel();
            Done.TrySetResult();
        }
    }
}
