using FabStack.Cluster.Infrastructure;
using FabStack.Cluster.Simulation;
using Serilog;

namespace FabStack.Cluster.Simulator;

// 가상 장비. 모의 장치를 자기 스캔 사이클로 돌리고, TCP 서버로 제어기의 명령을 받아 상태를 보고한다.
// 제어 로직(모듈, 시퀀스)은 여기 없다. 제어기(FabStack.Cluster.Controller)와는 TCP로만 이어진다.
internal class Program
{
    public const int Port = 15000;

    private const string HelpText = "[1] LL 벤트 밸브 무응답  [2] LL 압력 도달 실패  [3] 통신 단절 5초  [4] 로봇 암의 웨이퍼 제거  [5] LL Z축 무응답  [Q] 종료";

    static async Task Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss.fff} {Message:lj}{NewLine}{Exception}")
            .WriteTo.File("logs/simulator-.log", rollingInterval: RollingInterval.Day)
            .CreateLogger();

        // 1. 조립: 모의 장치 → 통신 창구 (스캔 등록 순서)
        SystemClock clock = new SystemClock();
        PeriodicScanCycle scanCycle = new PeriodicScanCycle(TimeSpan.FromMilliseconds(10));
        SimCluster sim = new SimCluster(SimTimings.Demo, chamberCount: 2, clock, scanCycle);

        TcpServerLink link = new TcpServerLink(Port, idleTimeout: TimeSpan.FromSeconds(3), retryDelay: TimeSpan.FromMilliseconds(200));
        _ = new SimDeviceHost(sim, link, reportPeriod: TimeSpan.FromMilliseconds(100), clock, scanCycle);

        // 2. 조립이 끝난 뒤에 통신과 스캔 시작
        link.Start();
        scanCycle.Start();
        Log.Information("가상 장비 시작. 포트 {Port}에서 제어기 접속 대기", link.Port);
        Log.Information("{Help:l}", HelpText);

        bool wasConnected = false;
        while (true)
        {
            if (scanCycle.Failure is not null)
            {
                Log.Error(scanCycle.Failure, "스캔 중 예외로 정지");
                break;
            }

            if (link.IsConnected != wasConnected)
            {
                wasConnected = link.IsConnected;
                Log.Information("제어기 {State:l}", wasConnected ? "접속됨" : "접속 끊김");
            }

            if (Console.KeyAvailable)
            {
                ConsoleKey key = Console.ReadKey(intercept: true).Key;
                if (key == ConsoleKey.Q) break;
                HandleKey(key, sim, link, scanCycle);
            }

            await Task.Delay(100);
        }

        await scanCycle.StopAsync();
        await link.StopAsync();
        Log.CloseAndFlush();
    }

    // 이상 상황 주입. 모의 장치는 스캔 스레드가 쓰고 있으므로 Invoke로 감싼다
    private static void HandleKey(ConsoleKey key, SimCluster sim, TcpServerLink link, PeriodicScanCycle scanCycle)
    {
        switch (key)
        {
            case ConsoleKey.D1:
                bool responds = scanCycle.Invoke(() => sim.Valves["LL.Vent"].RespondsToCommand = !sim.Valves["LL.Vent"].RespondsToCommand);
                Log.Warning("이상 상황 주입: LL 벤트 밸브 {State:l}", responds ? "정상" : "무응답");
                break;
            case ConsoleKey.D2:
                bool effective = scanCycle.Invoke(() => sim.VacuumModels["LL"].PumpEffective = !sim.VacuumModels["LL"].PumpEffective);
                Log.Warning("이상 상황 주입: LL 펌핑 {State:l}", effective ? "정상" : "압력이 내려가지 않음");
                break;
            case ConsoleKey.D3:
                link.DropConnection(TimeSpan.FromSeconds(5));
                Log.Warning("이상 상황 주입: 통신 단절 5초");
                break;
            case ConsoleKey.D4:
                scanCycle.Invoke(() => sim.Robot.RemoveWafer());
                Log.Warning("운전자 조치: 로봇 암의 웨이퍼를 손으로 꺼냄 (제어기에서 데이터 리셋을 한 뒤에 쓴다)");
                break;
            case ConsoleKey.D5:
                bool moves = scanCycle.Invoke(() => sim.Elevator.RespondsToCommand = !sim.Elevator.RespondsToCommand);
                Log.Warning("이상 상황 주입: LL Z축 {State:l}", moves ? "정상" : "무응답");
                break;
            default:
                Log.Information("{Help:l}", HelpText);
                break;
        }
    }
}
