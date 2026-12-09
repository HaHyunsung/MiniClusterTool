using FabStack.Cluster;
using FabStack.Cluster.Infrastructure;
using FabStack.Core;
using Serilog;

namespace FabStack.Cluster.Controller;

// 제어기(콘솔). 가상 장비(FabStack.Cluster.Simulator)에 TCP로 접속해 25매 시나리오를 돌린다.
// 장치는 전부 원격 장치(RemoteValve 등)이고, 모듈과 장비 계층은 테스트에서 쓰던 것 그대로다.
internal class Program
{
    private const string Host = "127.0.0.1";
    private const int Port = 15000;

    private const string HelpText = "[S] 사이클 스톱  [A] Abort  [C] Fault 해제  [H] Home  [R] Run  [Q] 종료";

    static async Task Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss.fff} {Message:lj}{NewLine}{Exception}")
            .WriteTo.File("logs/controller-.log", rollingInterval: RollingInterval.Day)
            .CreateLogger();

        // 1. 조립: 통신 창구 → 원격 장치 → 모듈 → 장비 (스캔 등록 순서)
        SystemClock clock = new SystemClock();
        PeriodicScanCycle scanCycle = new PeriodicScanCycle(TimeSpan.FromMilliseconds(10));

        TcpClientLink link = new TcpClientLink(Host, Port, idleTimeout: TimeSpan.FromSeconds(3), retryDelay: TimeSpan.FromSeconds(1));
        RemoteEquipment equipment = new RemoteEquipment(link, linkTimeout: TimeSpan.FromSeconds(3), clock, scanCycle);
        equipment.EventReceived += message => Log.Warning("장비 이벤트: {Device:l} {Text:l}", message.Device, message.Text);

        ClusterDevices devices = RemoteCluster.Create(equipment, chamberCount: 2, deviceTimeout: TimeSpan.FromSeconds(5), clock, scanCycle);

        ClusterSettings settings = new ClusterSettings(
            Setpoints: new VacuumSetpoints(VacuumLimit: 0.1, AtmosphereLimit: 750,
                                           PumpDownTimeout: TimeSpan.FromSeconds(10), VentTimeout: TimeSpan.FromSeconds(10)),
            ModuleTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(5)),
            ToolTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(10)),
            Recipe: new ProcessRecipe("Demo", Temperature: 200, GasOpen: new[] { true, false, true },
                                      HoldTime: TimeSpan.FromSeconds(2), RampTimeout: TimeSpan.FromSeconds(10)),
            WaferCount: 25);

        ModeSelector mode = new ModeSelector(OperationMode.Auto);
        ClusterTool tool = ClusterBuilder.Build(devices, settings, mode, clock, scanCycle);

        // 2. 조립이 끝난 뒤에 통신과 스캔 시작
        link.Start();
        scanCycle.Start();
        Log.Information("제어기 시작. {Host:l}:{Port} 접속 시도 (웨이퍼 {Count}매)", Host, Port, settings.WaferCount);
        Log.Information("{Help:l}", HelpText);

        // 3. 자동 기동: 접속 → Fault 해제 → Abort → Home → Run. 그 뒤는 키 입력으로 조작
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

            startStage = scanCycle.Invoke(() => AdvanceStartup(startStage, equipment, tool));

            // 화면 표시용 스냅샷은 스캔 lock 안에서 한 번에 읽는다
            string status = scanCycle.Invoke(() => Describe(tool, equipment));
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
                startStage = 4;                                 // 사람이 조작하기 시작하면 자동 기동은 그만둔다
                HandleKey(key, tool, scanCycle);
            }

            await Task.Delay(100);
        }

        await scanCycle.StopAsync();
        await link.StopAsync();
        Log.CloseAndFlush();
    }

    // 처음 접속하기 전에는 모든 원격 장치가 통신 단절 Fault 상태다. 접속되면 해제하고 기동한다
    private static int AdvanceStartup(int stage, RemoteEquipment equipment, ClusterTool tool)
    {
        switch (stage)
        {
            case 0:
                if (!equipment.Connected) return 0;
                tool.ClearFault();
                return 1;
            case 1:
                if (tool.Fault is not null) return 0;
                tool.Abort();
                return 2;
            case 2:
                return tool.State == OperationState.Aborted && tool.Home() ? 3 : 2;
            case 3:
                return tool.State == OperationState.Homed && tool.Run() ? 4 : 3;
            default:
                return stage;
        }
    }

    private static void HandleKey(ConsoleKey key, ClusterTool tool, PeriodicScanCycle scanCycle)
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
            default:
                Log.Information("{Help:l}", HelpText);
                break;
        }
    }

    private static void Report(string command, bool accepted) =>
        Log.Information("{Command:l} 명령 {Result:l}", command, accepted ? "수락" : "거부");

    // 한 줄 상태. 내용이 바뀔 때만 출력한다
    private static string Describe(ClusterTool tool, RemoteEquipment equipment)
    {
        int processed = tool.Cassette.Wafers.Count(w => w.State == WaferState.Processed);
        int inCassette = tool.Cassette.Slots.Count(w => w is not null);

        string line = $"{(equipment.Connected ? "연결" : "끊김")} | 완료 {processed}/{tool.Cassette.Wafers.Count} (카세트 {inCassette}매)"
                    + $" | Tool {tool.State}: {tool.CurrentStep?.Name ?? "-"}"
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
