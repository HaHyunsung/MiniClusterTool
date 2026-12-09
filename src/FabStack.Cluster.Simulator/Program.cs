using FabStack.Cluster;
using FabStack.Cluster.Infrastructure;
using FabStack.Cluster.Simulation;
using FabStack.Core;
using Serilog;

namespace FabStack.Cluster.Simulator;

// 한 프로세스 안에서 모의 장치와 제어 로직을 같이 돌려 25매 시나리오를 실시간으로 보여 준다.
// TCP로 두 프로세스를 나누기 전 단계의 데모다.
internal class Program
{
    private const string HelpText = "[S] 사이클 스톱  [A] Abort  [C] Fault 해제  [H] Home  [R] Run  " +
                                    "[1] LL 벤트 밸브 무응답  [2] LL 압력 도달 실패  [Q] 종료";

    static async Task Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss.fff} {Message:lj}{NewLine}{Exception}")
            .WriteTo.File("logs/simulator-.log", rollingInterval: RollingInterval.Day)
            .CreateLogger();

        // 1. 조립: 장치 → 모듈 → 장비 (스캔 등록 순서)
        SystemClock clock = new SystemClock();
        PeriodicScanCycle scanCycle = new PeriodicScanCycle(TimeSpan.FromMilliseconds(10));
        SimCluster sim = new SimCluster(SimTimings.Demo, chamberCount: 2, clock, scanCycle);

        ClusterSettings settings = new ClusterSettings(
            Setpoints: new VacuumSetpoints(VacuumLimit: 0.1, AtmosphereLimit: 750,
                                           PumpDownTimeout: TimeSpan.FromSeconds(10), VentTimeout: TimeSpan.FromSeconds(10)),
            ModuleTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(5)),
            ToolTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(10)),
            Recipe: new ProcessRecipe("Demo", Temperature: 200, GasOpen: new[] { true, false, true },
                                      HoldTime: TimeSpan.FromSeconds(2), RampTimeout: TimeSpan.FromSeconds(10)),
            WaferCount: 25);

        ModeSelector mode = new ModeSelector(OperationMode.Auto);
        ClusterTool tool = ClusterBuilder.Build(sim.Devices, settings, mode, clock, scanCycle);

        // 2. 조립이 끝난 뒤에 스캔 시작
        scanCycle.Start();
        Log.Information("미니 클러스터 툴 데모 시작 (웨이퍼 {Count}매)", settings.WaferCount);
        Log.Information("{Help:l}", HelpText);

        // 3. 자동 기동: Abort → Home → Run. 그 뒤는 키 입력으로 조작
        scanCycle.Invoke(() => tool.Abort());
        int startStage = 0;
        string lastStatus = "";
        bool completedLogged = false;

        while (true)
        {
            if (scanCycle.Failure is not null)
            {
                Log.Error(scanCycle.Failure, "스캔 중 예외로 정지");
                break;
            }

            if (startStage == 0 && scanCycle.Invoke(() => tool.State == OperationState.Aborted && tool.Home())) startStage = 1;
            else if (startStage == 1 && scanCycle.Invoke(() => tool.State == OperationState.Homed && tool.Run())) startStage = 2;

            // 화면 표시용 스냅샷은 스캔 lock 안에서 한 번에 읽는다
            string status = scanCycle.Invoke(() => Describe(tool));
            if (status != lastStatus)
            {
                Log.Information("{Status:l}", status);
                lastStatus = status;
            }

            if (!completedLogged && scanCycle.Invoke(() => tool.Cassette.IsComplete))
            {
                Log.Information("전체 완료: PM1 {Pm1}매, PM2 {Pm2}매",
                                tool.ProcessChambers[0].ProcessCount, tool.ProcessChambers[1].ProcessCount);
                completedLogged = true;
            }

            if (Console.KeyAvailable)
            {
                ConsoleKey key = Console.ReadKey(intercept: true).Key;
                if (key == ConsoleKey.Q) break;
                startStage = 2;                                 // 사람이 조작하기 시작하면 자동 기동은 그만둔다
                HandleKey(key, tool, sim, scanCycle);
            }

            await Task.Delay(100);
        }

        await scanCycle.StopAsync();
        Log.CloseAndFlush();
    }

    private static void HandleKey(ConsoleKey key, ClusterTool tool, SimCluster sim, PeriodicScanCycle scanCycle)
    {
        switch (key)
        {
            case ConsoleKey.S: Report("사이클 스톱", scanCycle.Invoke(tool.Stop)); break;
            case ConsoleKey.A: Report("Abort", scanCycle.Invoke(tool.Abort)); break;
            case ConsoleKey.H: Report("Home", scanCycle.Invoke(tool.Home)); break;
            case ConsoleKey.R: Report("Run", scanCycle.Invoke(tool.Run)); break;
            case ConsoleKey.C:
                scanCycle.Invoke(tool.ClearFault);
                Log.Information("Fault 해제");
                break;
            case ConsoleKey.D1:
                bool responds = scanCycle.Invoke(() => sim.Valves["LL.Vent"].RespondsToCommand = !sim.Valves["LL.Vent"].RespondsToCommand);
                Log.Warning("이상 상황 주입: LL 벤트 밸브 {State:l}", responds ? "정상" : "무응답");
                break;
            case ConsoleKey.D2:
                bool effective = scanCycle.Invoke(() => sim.VacuumModels["LL"].PumpEffective = !sim.VacuumModels["LL"].PumpEffective);
                Log.Warning("이상 상황 주입: LL 펌핑 {State:l}", effective ? "정상" : "압력이 내려가지 않음");
                break;
            default:
                Log.Information("{Help:l}", HelpText);
                break;
        }
    }

    private static void Report(string command, bool accepted) =>
        Log.Information("{Command:l} 명령 {Result:l}", command, accepted ? "수락" : "거부");

    // 한 줄 상태. 내용이 바뀔 때만 출력한다
    private static string Describe(ClusterTool tool)
    {
        int processed = tool.Cassette.Wafers.Count(w => w.State == WaferState.Processed);
        int inCassette = tool.Cassette.Slots.Count(w => w is not null);

        string line = $"완료 {processed}/{tool.Cassette.Wafers.Count} (카세트 {inCassette}매) | Tool {tool.State}: {tool.CurrentStep?.Name ?? "-"}"
                    + $" | {Describe(tool.LoadLock, tool.LoadLock.Wafer)} | {Describe(tool.TransferModule, null)}";
        foreach (ProcessChamber pm in tool.ProcessChambers)
            line += $" | {Describe(pm, pm.Wafer)}";
        if (tool.Fault is not null)
            line += $" | FAULT {tool.Fault.Source} {tool.Fault.Code}: {tool.Fault.Message}";
        return line;
    }

    private static string Describe(ModuleBase module, Wafer? wafer) =>
        $"{module.Name} {module.State}" + (wafer is null ? "" : $" [W{wafer.Id}]");
}
