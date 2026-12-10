using System;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FabStack.Cluster.Infrastructure
{
    // TCP 연결 하나를 유지하는 통신 루프. 끊기면 다시 잡는다(클라이언트는 재접속, 서버는 다시 수락).
    // 스캔 스레드와는 큐 두 개(수신 inbound, 송신 outbound)로만 만난다.
    public abstract class TcpLink : ILink, IAsyncDisposable
    {
        #region Fields
        private readonly ConcurrentQueue<LinkMessage> inbound = new();
        private readonly Channel<LinkMessage> outbound = Channel.CreateUnbounded<LinkMessage>();
        private readonly TimeSpan idleTimeout;      // 이 시간 동안 아무것도 못 받으면 끊긴 것으로 본다
        private readonly TimeSpan retryDelay;       // 끊긴 뒤 다시 잡기까지 대기
        private CancellationTokenSource? cancellation;
        private Task? loop;
        private volatile bool connected;
        private volatile TcpClient? current;
        #endregion

        #region Properties
        public bool IsConnected => connected;
        #endregion

        #region Constructor
        protected TcpLink(TimeSpan idleTimeout, TimeSpan retryDelay)
        {
            this.idleTimeout = idleTimeout;
            this.retryDelay = retryDelay;
        }
        #endregion

        #region Methods
        public void Send(LinkMessage message)
        {
            if (connected) outbound.Writer.TryWrite(message);
        }

        public bool TryReceive([MaybeNullWhen(false)] out LinkMessage message) => inbound.TryDequeue(out message);

        public void Start()
        {
            if (loop is not null) throw new InvalidOperationException("이미 시작했습니다.");

            OnStart();
            cancellation = new CancellationTokenSource();
            loop = Task.Run(() => RunAsync(cancellation.Token));
        }

        public async Task StopAsync()
        {
            if (cancellation is null || loop is null) return;

            cancellation.Cancel();
            await loop;
            cancellation.Dispose();
            cancellation = null;
            loop = null;
            OnStop();
        }

        public async ValueTask DisposeAsync() => await StopAsync();

        // 지금 연결을 강제로 끊는다(통신 단절 주입). 통신 루프가 알아서 다시 잡는다
        public void DropConnection() => current?.Close();

        protected virtual void OnStart() { }
        protected virtual void OnStop() { }

        // 연결 하나를 얻는다. 클라이언트는 접속, 서버는 수락
        protected abstract Task<TcpClient> AcquireAsync(CancellationToken token);

        private async Task RunAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    using TcpClient client = await AcquireAsync(token);
                    client.NoDelay = true;
                    current = client;

                    while (outbound.Reader.TryRead(out _)) { }      // 끊겨 있던 동안 쌓인 것은 버린다
                    connected = true;

                    await PumpAsync(client.GetStream(), token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    // 접속 실패, 끊김, 무수신, 깨진 프레임: 전부 같은 처리. 잠시 뒤 다시 잡는다
                }
                finally
                {
                    connected = false;
                    current = null;
                }

                try
                {
                    await Task.Delay(retryDelay, token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }

        // 수신과 송신을 같이 돌리다가 한쪽이 끝나면(끊김) 둘 다 정리한다
        private async Task PumpAsync(NetworkStream stream, CancellationToken token)
        {
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            Task receive = ReceiveAsync(stream, linked.Token);
            Task send = SendAsync(stream, linked.Token);

            await Task.WhenAny(receive, send);
            linked.Cancel();
            try
            {
                await Task.WhenAll(receive, send);
            }
            catch (Exception)
            {
                // 끊긴 이유는 구분하지 않는다
            }

            token.ThrowIfCancellationRequested();
        }

        private async Task ReceiveAsync(NetworkStream stream, CancellationToken token)
        {
            FrameBuffer frames = new FrameBuffer();
            byte[] chunk = new byte[8192];

            while (true)
            {
                using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                idle.CancelAfter(idleTimeout);

                int read = await stream.ReadAsync(chunk, idle.Token);
                if (read == 0) throw new IOException("상대가 연결을 닫았습니다.");

                frames.Append(chunk.AsSpan(0, read));
                while (frames.TryRead(out byte[] payload))
                    inbound.Enqueue(LinkCodec.Decode(payload));
            }
        }

        private async Task SendAsync(NetworkStream stream, CancellationToken token)
        {
            await foreach (LinkMessage message in outbound.Reader.ReadAllAsync(token))
                await stream.WriteAsync(LinkCodec.Encode(message), token);
        }
        #endregion
    }

    // 제어기 쪽: 장비에 접속한다. 끊기면 자동으로 재접속한다
    public sealed class TcpClientLink : TcpLink
    {
        private readonly string host;
        private readonly int port;

        public TcpClientLink(string host, int port, TimeSpan idleTimeout, TimeSpan retryDelay)
            : base(idleTimeout, retryDelay)
        {
            this.host = host;
            this.port = port;
        }

        protected override async Task<TcpClient> AcquireAsync(CancellationToken token)
        {
            TcpClient client = new TcpClient();
            try
            {
                await client.ConnectAsync(host, port, token);
                return client;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }
    }

    // 장비(시뮬레이터) 쪽: 제어기 하나의 접속을 받는다
    public sealed class TcpServerLink : TcpLink
    {
        private readonly int requestedPort;
        private TcpListener? listener;
        private DateTime refuseUntil = DateTime.MinValue;

        public int Port { get; private set; }       // 실제로 열린 포트 (0을 주면 빈 포트가 잡힌다)

        public TcpServerLink(int port, TimeSpan idleTimeout, TimeSpan retryDelay)
            : base(idleTimeout, retryDelay)
        {
            requestedPort = port;
        }

        // 지금 연결을 끊고 duration 동안 접속을 받지 않는다(통신 단절 주입)
        public void DropConnection(TimeSpan duration)
        {
            refuseUntil = DateTime.UtcNow + duration;
            DropConnection();
        }

        protected override void OnStart()
        {
            listener = new TcpListener(IPAddress.Loopback, requestedPort);
            listener.Start();
            Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        }

        protected override void OnStop()
        {
            listener?.Stop();
            listener = null;
        }

        protected override async Task<TcpClient> AcquireAsync(CancellationToken token)
        {
            TimeSpan wait = refuseUntil - DateTime.UtcNow;
            if (wait > TimeSpan.Zero)
            {
                listener!.Stop();                   // 닫아 두어야 상대의 접속 시도가 실패한다
                await Task.Delay(wait, token);
                listener = new TcpListener(IPAddress.Loopback, Port);
                listener.Start();
            }

            return await listener!.AcceptTcpClientAsync(token);
        }
    }
}
