using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FabStack.Core;

namespace FabStack.Cluster.Infrastructure
{
    // 실행용 스캔 사이클. 정해진 주기마다 등록된 Scan을 등록 순서대로 부른다(PLC 태스크와 같다).
    //
    // 사용 순서: 장치·모듈·장비를 전부 만든 뒤(생성자들이 Register) Start()를 부른다.
    // 스캔과 외부 명령은 lock 하나로 직렬화한다. UI·통신 스레드는 모듈을 직접 건드리지 말고 Invoke로 감싼다.
    public sealed class PeriodicScanCycle : IScanCycle, IScanInvoker, IAsyncDisposable
    {
        #region Fields
        private readonly List<Action> scans = new();
        private readonly object gate = new();
        private CancellationTokenSource? cancellation;
        private Task? loop;
        #endregion

        #region Properties
        public TimeSpan Period { get; }
        public bool IsStarted { get; private set; }
        public long ScanCount { get; private set; }             // 끝낸 스캔 횟수
        public Exception? Failure { get; private set; }         // Scan에서 예외가 나면 스캔을 멈추고 여기에 남긴다
        #endregion

        #region Constructor
        public PeriodicScanCycle(TimeSpan period)
        {
            Period = period;
        }
        #endregion

        #region Methods
        // 조립 단계에서만 등록할 수 있다. 돌기 시작한 뒤에 끼워 넣으면 스캔 순서를 보장할 수 없다
        public void Register(Action scan)
        {
            lock (gate)
            {
                if (IsStarted) throw new InvalidOperationException("스캔 시작 후에는 등록할 수 없습니다.");
                scans.Add(scan);
            }
        }

        public void Start()
        {
            lock (gate)
            {
                if (IsStarted) throw new InvalidOperationException("이미 시작했습니다.");
                IsStarted = true;
            }

            cancellation = new CancellationTokenSource();
            loop = Task.Run(() => RunAsync(cancellation.Token));
        }

        // 스캔 사이에 끼워서 실행한다. 명령(tool.Run 등)과 상태 읽기(화면 표시용 스냅샷)에 쓴다
        public void Invoke(Action action)
        {
            lock (gate)
                action();
        }

        public T Invoke<T>(Func<T> function)
        {
            lock (gate)
                return function();
        }

        public async Task StopAsync()
        {
            if (cancellation is null || loop is null) return;

            cancellation.Cancel();
            await loop;
            cancellation.Dispose();
            cancellation = null;
            loop = null;
        }

        public async ValueTask DisposeAsync() => await StopAsync();

        private async Task RunAsync(CancellationToken token)
        {
            using PeriodicTimer timer = new PeriodicTimer(Period);
            try
            {
                while (await timer.WaitForNextTickAsync(token))
                {
                    if (!ScanOnce()) return;
                }
            }
            catch (OperationCanceledException)
            {
                // StopAsync로 정상 종료
            }
        }

        // await가 없는 구간이라 lock을 쓸 수 있다. 예외가 나면 false
        private bool ScanOnce()
        {
            lock (gate)
            {
                try
                {
                    foreach (Action scan in scans)
                        scan();
                    ScanCount++;
                    return true;
                }
                catch (Exception exception)
                {
                    Failure = exception;
                    return false;
                }
            }
        }
        #endregion
    }
}
