using FabStack.Cluster;
using FabStack.Cluster.Infrastructure;
using FabStack.Core;
using Serilog;

namespace FabStack.Cluster.Controller;

// 제어기(콘솔). 가상 장비(FabStack.Cluster.Simulator)에 TCP로 접속해 기본 Lot 레시피로 랏 하나를 돌린다.
// 화면 없이 로그로 동작을 확인할 때 쓴다. 조립은 WPF 제어기(FabStack.Cluster.Ui)와 같은 ClusterRuntime을 쓴다.
internal class Program
{
    private const string HelpText = "[S] 사이클 스톱  [A] Abort  [C] Fault 해제  [H] Home  [R] Run  " +
                                    "[N] 랏 투입·시작  [U] 랏 배출  [L] 알람  [W] 웨이퍼 이력  [V] 레시피 버전  [Q] 종료";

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
        Log.Information("DB {Path:l}, Lot 레시피 {Name:l}", runtime.Database.Path, runtime.Options.LotRecipeName);

        // 2. 조립이 끝난 뒤에 통신과 스캔 시작
        runtime.Start();
        Log.Information("제어기 시작. {Host:l}:{Port} 접속 시도 (카세트 {Count}칸)",
                        runtime.Options.Host, runtime.Options.Port, runtime.Options.SlotCount);
        Log.Information("{Help:l}", HelpText);

        // 3. 자동 기동: 접속 → Fault 해제 → Abort → Home → Run → (LL 문 열림) 랏 투입·시작. 그 뒤는 키 입력으로 조작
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
            if (startStage == 4 && scanCycle.Invoke(() => tool.LoadPermissive.IsAllowed))
            {
                StartNewLot(runtime);
                startStage = 5;
            }

            // 화면 표시용 스냅샷은 스캔 lock 안에서 한 번에 읽는다
            string status = scanCycle.Invoke(() => Describe(tool, equipment, alarms));
            if (status != lastStatus)
            {
                Log.Information("{Status:l}", status);
                lastStatus = status;
            }

            bool completed = scanCycle.Invoke(() => tool.LotState == LotState.Completed);
            if (completed && !completedLogged)
                Log.Information("랏 완료: PM1 {Pm1}매, PM2 {Pm2}매. [U]로 배출",
                                tool.ProcessChambers[0].ProcessCount, tool.ProcessChambers[1].ProcessCount);
            completedLogged = completed;

            if (Console.KeyAvailable)
            {
                ConsoleKey key = Console.ReadKey(intercept: true).Key;
                if (key == ConsoleKey.Q) break;
                startStage = 5;                                 // 사람이 조작하기 시작하면 자동 기동은 그만둔다
                HandleKey(key, runtime);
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

    // 랏 투입 → 기본 Lot 레시피로 시작. 레시피는 스캔 밖에서 읽고, 장비 조작만 스캔 사이에 끼운다
    private static void StartNewLot(ClusterRuntime runtime)
    {
        ClusterTool tool = runtime.Tool;
        LotRecipe? recipe = runtime.LotRecipes.GetLatest(runtime.Options.LotRecipeName);
        if (recipe is null)
        {
            Log.Warning("Lot 레시피 {Name:l} 없음", runtime.Options.LotRecipeName);
            return;
        }

        LotJob job = LotJob.Resolve(recipe, runtime.Recipes);
        string lotId = $"LOT-{DateTime.Now:yyyyMMdd-HHmmss}";
        string result = runtime.ScanCycle.Invoke(() =>
        {
            if (tool.LotState == LotState.None && !tool.LoadLot(lotId))
                return "투입 거부: " + tool.LoadPermissive.BlockedReasonsText;

            IReadOnlyList<string> blocked = tool.StartBlockedReasons(job);
            if (blocked.Count > 0) return "시작 거부: " + string.Join(" | ", blocked);

            return tool.StartLot(job) ? $"시작: {tool.Cassette!.Id}, {recipe.Name} v{recipe.Version}, 웨이퍼 {recipe.Slots.Count}매" : "시작 거부";
        });
        Log.Information("랏 {Result:l}", result);
    }

    private static void HandleKey(ConsoleKey key, ClusterRuntime runtime)
    {
        ClusterTool tool = runtime.Tool;
        PeriodicScanCycle scanCycle = runtime.ScanCycle;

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
            case ConsoleKey.N:
                StartNewLot(runtime);
                break;
            case ConsoleKey.U:
                Report("랏 배출", scanCycle.Invoke(tool.UnloadLot));
                break;
            case ConsoleKey.L:
                PrintAlarms(scanCycle.Invoke(() => runtime.Alarms.Active.ToList()), runtime.Queries);
                break;
            case ConsoleKey.W:
                PrintWafers(runtime.Queries);
                break;
            case ConsoleKey.V:
                foreach (string name in runtime.Recipes.GetNames())
                    foreach (ProcessRecipe version in runtime.Recipes.GetVersions(name))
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
            Log.Information("  {Lot:l} W{Wafer} {Chamber:l} {Started:HH:mm:ss}~{Ended:HH:mm:ss} {Result} 레시피 {Recipe:l}",
                            entry.LotId, entry.WaferId, entry.Chamber, entry.StartedAt.ToLocalTime(), entry.EndedAt.ToLocalTime(),
                            entry.Result, entry.Recipe is null ? "(없음)" : $"{entry.Recipe.Name} v{entry.Recipe.Version} {entry.Recipe.Temperature}도");
    }

    private static void Report(string command, bool accepted) =>
        Log.Information("{Command:l} 명령 {Result:l}", command, accepted ? "수락" : "거부");

    // 한 줄 상태. 내용이 바뀔 때만 출력한다
    private static string Describe(ClusterTool tool, RemoteEquipment equipment, AlarmManager alarms)
    {
        Cassette? cassette = tool.Cassette;
        int processed = cassette?.Wafers.Count(w => w.State == WaferState.Processed) ?? 0;
        int inCassette = cassette?.Slots.Count(w => w is not null) ?? 0;

        string line = $"{(equipment.Connected ? "연결" : "끊김")} | 랏 {tool.LotState}"
                    + (cassette is null ? "" : $" 완료 {processed}/{cassette.Wafers.Count} (카세트 {inCassette}매)")
                    + $" | Tool {tool.State}: {tool.CurrentStep?.Name ?? "-"}"
                    + $" | {Describe(tool.LoadLock, null)} | {Describe(tool.TransferModule, null)}";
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
