using FabStack.Cluster;
using FabStack.Cluster.Infrastructure;
using FabStack.Core;
using Serilog;

namespace FabStack.Cluster.Controller;

// 제어기(콘솔). 가상 장비(FabStack.Cluster.Simulator)에 TCP로 접속해 카세트 한 랏(기본 10매) 시나리오를 돌린다.
// 화면 없이 로그로 동작을 확인할 때 쓴다. 조립은 WPF 제어기(FabStack.Cluster.Ui)와 같은 ClusterRuntime을 쓴다.
internal class Program
{
    private const string HelpText = "[S] 사이클 스톱  [A] Abort  [C] Fault 해제  [H] Home  [R] Run  " +
                                    "[L] 알람  [W] 웨이퍼 이력  [V] 레시피 버전  [Q] 종료";

    static async Task Main(string[] args)
    {
        Log.Logger = new LoggerConfiguration()
            .MinimumLevel.Debug()
            .WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss.fff} {Message:lj}{NewLine}{Exception}")
            .WriteTo.File("logs/controller-.log", rollingInterval: RollingInterval.Day)
            .CreateLogger();

        // 1. 조립은 WPF 제어기와 같은 ClusterRuntime이 한다 (DB → 통신 창구 → 원격 장치 → 모듈 → 장비 → 알람)
        ClusterRuntime runtime = new ClusterRuntime(new RuntimeOptions());
        PeriodicScanCycle scanCycle = runtime.ScanCycle;
        RemoteEquipment equipment = runtime.Equipment;
        ClusterTool tool = runtime.Tool;
        AlarmManager alarms = runtime.Alarms;
        equipment.EventReceived += message => Log.Warning("장비 이벤트: {Device:l} {Text:l}", message.Device, message.Text);
        Log.Information("DB {Path:l}, 레시피 {Name:l} v{Version}", runtime.Database.Path, runtime.Recipe.Name, runtime.Recipe.Version);

        // 2. 조립이 끝난 뒤에 통신과 스캔 시작
        runtime.Start();
        Log.Information("제어기 시작. {Host:l}:{Port} 접속 시도 (웨이퍼 {Count}매)",
                        runtime.Options.Host, runtime.Options.Port, runtime.Options.WaferCount);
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
            string status = scanCycle.Invoke(() => Describe(tool, equipment, alarms));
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
                HandleKey(key, tool, scanCycle, alarms, runtime.Queries, runtime.Recipes);
            }

            await Task.Delay(100);
        }

        await runtime.StopAsync();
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

    private static void HandleKey(ConsoleKey key, ClusterTool tool, PeriodicScanCycle scanCycle,
                                  AlarmManager alarms, SqliteHistoryQueries queries, SqliteRecipeRepository recipes)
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
            case ConsoleKey.L:
                PrintAlarms(scanCycle.Invoke(() => alarms.Active.ToList()), queries);
                break;
            case ConsoleKey.W:
                PrintWafers(queries);
                break;
            case ConsoleKey.V:
                foreach (ProcessRecipe version in recipes.GetVersions(tool.Recipe.Name))
                    Log.Information("레시피 {Name:l} v{Version}: {Temperature}도, 가스 {Gas:l}, 유지 {Hold}초",
                                    version.Name, version.Version, version.Temperature,
                                    string.Join("", version.GasOpen.Select(open => open ? "O" : "-")), version.HoldTime.TotalSeconds);
                break;
            default:
                Log.Information("{Help:l}", HelpText);
                break;
        }
    }

    // 활성 알람은 메모리(AlarmManager), 이력은 DB에서 읽는다
    private static void PrintAlarms(List<Alarm> active, SqliteHistoryQueries queries)
    {
        Log.Information("활성 알람 {Count}건", active.Count);
        foreach (Alarm alarm in active)
            Log.Information("  [{Severity}] {Code:l} {Source:l}: {Message:l} ({Raised:HH:mm:ss})",
                            alarm.Severity, alarm.Code, alarm.Source, alarm.Message, alarm.RaisedAt.ToLocalTime());

        DateTimeOffset now = DateTimeOffset.Now;
        IReadOnlyList<Alarm> history = queries.GetAlarms(now.AddHours(-1), now.AddMinutes(1));
        Log.Information("최근 1시간 알람 이력 {Count}건 (최근 10건 표시)", history.Count);
        foreach (Alarm alarm in history.Take(10))
            Log.Information("  {Raised:HH:mm:ss} ~ {Cleared:l} [{Severity}] {Code:l} {Source:l}",
                            alarm.RaisedAt.ToLocalTime(), alarm.ClearedAt?.ToLocalTime().ToString("HH:mm:ss") ?? "활성",
                            alarm.Severity, alarm.Code, alarm.Source);
    }

    private static void PrintWafers(SqliteHistoryQueries queries)
    {
        IReadOnlyList<WaferHistoryEntry> entries = queries.GetRecentWafers(10);
        Log.Information("웨이퍼 처리 이력 최근 {Count}건", entries.Count);
        foreach (WaferHistoryEntry entry in entries)
            Log.Information("  {Cassette:l} W{Wafer} {Chamber:l} {Started:HH:mm:ss}~{Ended:HH:mm:ss} {Result} 레시피 {Recipe:l}",
                            entry.CassetteId, entry.WaferId, entry.Chamber, entry.StartedAt.ToLocalTime(), entry.EndedAt.ToLocalTime(),
                            entry.Result, entry.Recipe is null ? "(없음)" : $"{entry.Recipe.Name} v{entry.Recipe.Version} {entry.Recipe.Temperature}도");
    }

    private static void Report(string command, bool accepted) =>
        Log.Information("{Command:l} 명령 {Result:l}", command, accepted ? "수락" : "거부");

    // 한 줄 상태. 내용이 바뀔 때만 출력한다
    private static string Describe(ClusterTool tool, RemoteEquipment equipment, AlarmManager alarms)
    {
        int processed = tool.Cassette.Wafers.Count(w => w.State == WaferState.Processed);
        int inCassette = tool.Cassette.Slots.Count(w => w is not null);

        string line = $"{(equipment.Connected ? "연결" : "끊김")} | 완료 {processed}/{tool.Cassette.Wafers.Count} (카세트 {inCassette}매)"
                    + $" | Tool {tool.State}: {tool.CurrentStep?.Name ?? "-"}"
                    + $" | {Describe(tool.LoadLock, tool.LoadLock.Wafer)} | {Describe(tool.TransferModule, null)}";
        foreach (ProcessChamber pm in tool.ProcessChambers)
            line += $" | {Describe(pm, pm.Wafer)}";
        if (alarms.Active.Count > 0)
            line += $" | 알람 {alarms.Active.Count}건";
        if (tool.Fault is not null)
            line += $" | FAULT {tool.Fault.Source} {tool.Fault.Code}: {tool.Fault.Message}";
        return line;
    }

    private static string Describe(ModuleBase module, Wafer? wafer) =>
        $"{module.Name} {module.State}" + (wafer is null ? "" : $" [W{wafer.Id}]");
}
