using System;
using System.Linq;
using System.Threading.Tasks;
using FabStack.Core;

namespace FabStack.Cluster.Infrastructure
{
    // 제어기 실행 설정. 값을 주지 않으면 데모 기본값
    public sealed record RuntimeOptions(
        string Host = "127.0.0.1",
        int Port = 15000,
        string DatabasePath = "cluster.db",
        string RecipeName = "Demo",             // 기본 Process 레시피 이름 (DB에 처음 한 번만 만든다)
        string LotRecipeName = "Demo-Lot",      // 기본 Lot 레시피 이름 (DB에 처음 한 번만 만든다)
        int ChamberCount = 2,
        int SlotCount = 10);                    // 카세트 슬롯 수

    // 제어기 한 벌의 조립과 기동·정지. 콘솔 제어기와 WPF 제어기가 같이 쓴다.
    //
    // 조립 순서 = 스캔 순서: 통신 창구 → 원격 장치 → 모듈 → 장비 → 알람.
    // 생성자는 조립만 하고, Start()가 통신과 스캔을 시작한다.
    // 스캔이 돌기 시작한 뒤에는 Tool·Mode·Alarms·Equipment를 반드시 ScanCycle.Invoke 안에서만 만진다.
    public sealed class ClusterRuntime : IAsyncDisposable
    {
        #region Fields
        public const string LinkAlarmSource = "TCP";

        private static readonly TimeSpan Retention = TimeSpan.FromDays(90);

        private readonly TcpClientLink link;
        private readonly SqliteHistoryWriter history;
        #endregion

        #region Properties
        public RuntimeOptions Options { get; }
        public PeriodicScanCycle ScanCycle { get; }
        public RemoteEquipment Equipment { get; }
        public ModeSelector Mode { get; }
        public ClusterTool Tool { get; }
        public AlarmManager Alarms { get; }
        public SqliteDatabase Database { get; }
        public SqliteRecipeRepository Recipes { get; }
        public SqliteLotRecipeRepository LotRecipes { get; }
        public SqliteHistoryQueries Queries { get; }
        #endregion

        #region Constructor
        public ClusterRuntime(RuntimeOptions options)
        {
            Options = options;
            SystemClock clock = new SystemClock();

            // 0. DB: 스키마·정리 → 기본 레시피(없을 때만 1버전으로 저장)
            Database = new SqliteDatabase(options.DatabasePath);
            Database.Initialize(clock.Now, Retention);
            Recipes = new SqliteRecipeRepository(Database, clock);
            LotRecipes = new SqliteLotRecipeRepository(Database, clock);
            SeedRecipes(options);
            Queries = new SqliteHistoryQueries(Database, Recipes);
            history = new SqliteHistoryWriter(Database);

            // 1. 조립
            ScanCycle = new PeriodicScanCycle(TimeSpan.FromMilliseconds(10));

            link = new TcpClientLink(options.Host, options.Port, idleTimeout: TimeSpan.FromSeconds(3), retryDelay: TimeSpan.FromSeconds(1));
            Equipment = new RemoteEquipment(link, linkTimeout: TimeSpan.FromSeconds(3), clock, ScanCycle);

            ClusterDevices devices = RemoteCluster.Create(Equipment, options.ChamberCount, deviceTimeout: TimeSpan.FromSeconds(5), clock, ScanCycle);

            ClusterSettings settings = new ClusterSettings(
                Setpoints: new VacuumSetpoints(VacuumLimit: 0.1, AtmosphereLimit: 750,
                                               PumpDownTimeout: TimeSpan.FromSeconds(20), VentTimeout: TimeSpan.FromSeconds(20)),
                ModuleTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(5)),
                ToolTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(10)),
                SlotCount: options.SlotCount);

            Mode = new ModeSelector(OperationMode.Auto);
            Tool = ClusterBuilder.Build(devices, settings, Mode, clock, ScanCycle, history);
            Alarms = new AlarmManager(new IFaultSource[] { Tool }, SeverityOf, history, clock, ScanCycle, AlarmOf);

            ScanCycle.Register(StartupScan);
        }
        #endregion

        #region Methods
        // 조립이 끝난 뒤에 기록 작업, 통신, 스캔을 시작한다
        public void Start()
        {
            history.Start();
            link.Start();
            ScanCycle.Start();
        }

        public async Task StopAsync()
        {
            await ScanCycle.StopAsync();
            await link.StopAsync();
            await history.StopAsync();
        }

        // 기본 공정: 가스 1 → 가스 3 → 가스 2 → 가스 3 을 2초씩 (원료 → 퍼지 → 반응 → 퍼지 한 사이클 모양)
        private static IReadOnlyList<ProcessStep> DemoSteps()
        {
            TimeSpan each = TimeSpan.FromSeconds(2);
            return new[]
            {
                new ProcessStep(new[] { true, false, false }, each),
                new ProcessStep(new[] { false, false, true }, each),
                new ProcessStep(new[] { false, true, false }, each),
                new ProcessStep(new[] { false, false, true }, each)
            };
        }

        public async ValueTask DisposeAsync() => await StopAsync();

        // 처음 실행한 DB에는 레시피가 없다. 바로 돌려 볼 수 있게 기본 Process 레시피와,
        // 모든 슬롯을 그 레시피로 자동 챔버에서 처리하는 기본 Lot 레시피, 그리고 시연용 레시피(DemoRecipes)를 넣어 둔다.
        // 기본 레시피는 이름마다 한 번만 넣는다(Database.ClaimSeed). 운전자가 지운 것을 다음 기동 때 다시 만들지 않는다
        private void SeedRecipes(RuntimeOptions options)
        {
            SeedProcess(new ProcessRecipe(options.RecipeName, Temperature: 200, Steps: DemoSteps(), RampTimeout: TimeSpan.FromSeconds(15)));
            SeedLot(new LotRecipe(options.LotRecipeName,
                                  Enumerable.Range(1, options.SlotCount).Select(slot => new LotSlot(slot, options.RecipeName)).ToList()));

            // 시연용 레시피(ALD 사이클 공정 + 4매 랏). 이미 쓰던 DB에도 한 번 넣는다
            if (options.SlotCount < DemoRecipes.WaferCount) return;
            SeedProcess(DemoRecipes.Process());
            SeedLot(DemoRecipes.Lot());
        }

        private void SeedProcess(ProcessRecipe recipe)
        {
            if (Database.ClaimSeed("Process", recipe.Name) && Recipes.GetLatest(recipe.Name) is null)
                Recipes.SaveNewVersion(recipe);
        }

        // 슬롯이 가리키는 Process 레시피가 없으면(운전자가 지웠으면) 넣지 않는다
        private void SeedLot(LotRecipe recipe)
        {
            if (Database.ClaimSeed("Lot", recipe.Name) && LotRecipes.GetLatest(recipe.Name) is null
                && recipe.Slots.All(slot => Recipes.GetLatest(slot.ProcessRecipe) is not null))
                LotRecipes.SaveNewVersion(recipe);
        }

        // 켠 직후(None)에는 장비가 어떤 상태로 있는지 모른다. 장비와 통신이 되면 Abort를 한 번 실행해
        // 안전 상태(밸브 닫힘, 펌프 정지)를 만들고 Aborted에서 시작한다. 그래서 운전자는 Home부터 누르면 된다.
        // Fault가 걸려 있으면(기동 시 접속 실패 등) 해제된 뒤에 한다
        private void StartupScan()
        {
            if (Tool.State == OperationState.None && Equipment.Connected && Tool.Fault is null)
                Tool.Abort();
        }

        // 통신 단절은 장비 전체를 세워야 하므로 Fatal. 나머지는 해당 모듈이 서는 Alarm
        public static AlarmSeverity SeverityOf(Fault fault) =>
            fault.Code is RemoteFault.LinkDown ? AlarmSeverity.Fatal : AlarmSeverity.Alarm;

        // 통신이 끊기면 원격 장치마다 LinkDown Fault가 생긴다. 원인은 하나이므로 알람은 한 건으로 모은다
        public static Fault AlarmOf(Fault fault) =>
            fault.Code is RemoteFault.LinkDown ? new Fault(LinkAlarmSource, RemoteFault.LinkDown, "장비와 통신 단절") : fault;
        #endregion
    }
}
