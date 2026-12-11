using System;
using System.Collections.Generic;
using System.Linq;
using FabStack.Core;
using FabStack.Cluster;

namespace FabStack.Core.Tests
{
    // 장비 전체(LL 1 + TM 1 + PM 2)를 가짜 장치로 조립해 랏과 웨이퍼 흐름을 검증한다.
    // 스캔 순서: 모든 장치·물리 모델 → 모듈(LL, TM, PM1, PM2) → 장비
    public class ClusterToolTest
    {
        #region Fields
        private static readonly TimeSpan Scan = TimeSpan.FromMilliseconds(10);
        private static readonly TimeSpan Working = TimeSpan.FromMilliseconds(100);
        private static readonly TimeSpan DeviceTimeout = TimeSpan.FromSeconds(1);

        private readonly FakeClock clock = new();
        private readonly FakeScanCycle scanCycle;
        private readonly ModeSelector mode = new(OperationMode.Auto);
        private readonly Dictionary<string, SimValve> vents = new();   // 챔버 이름 → 벤트 밸브 (이상 상황 주입용)
        private readonly Dictionary<string, SimPump> pumps = new();    // 챔버 이름 → 펌프 (이상 상황 주입용)
        private readonly Dictionary<string, SimValve> gates = new();   // PM 이름 → 슬롯 게이트 (이상 상황 주입용)
        private readonly Dictionary<string, double> pumpRates = new(); // 챔버 이름 → 펌핑 속도 Torr/s (Build 전에 넣는다. 없으면 4000)
        private readonly CapturingHistory history = new();

        private SimServoAxis lift = null!;
        private LoadLock loadLock = null!;
        private TransferModule tm = null!;
        private ProcessChamber pm1 = null!;
        private ProcessChamber pm2 = null!;
        private ClusterTool tool = null!;
        #endregion

        #region Constructor
        public ClusterToolTest()
        {
            scanCycle = new FakeScanCycle(clock, Scan);
        }
        #endregion

        #region Methods
        private SimValve Valve(string name) => new SimValve(name, ValveState.Closed, Working, DeviceTimeout, clock, scanCycle);

        // 펌프·펌핑 밸브·벤트·압력 센서·물리 모델을 만들어 챔버로 묶는다. 초기 압력은 대기압
        private VacuumChamber Chamber(string name)
        {
            SimPump pump = new SimPump($"{name}.Pump", PumpState.Stopped, Working, DeviceTimeout, clock, scanCycle);
            SimValve pumpValve = Valve($"{name}.PumpValve");
            SimValve ventValve = Valve($"{name}.Vent");
            SimAnalogSensor pressure = new SimAnalogSensor($"{name}.Pressure", 760, -1, 1000, scanCycle);
            _ = new SimVacuumModel(pressure, pump, pumpValve, ventValve,
                                    pumpRate: pumpRates.GetValueOrDefault(name, 4000), ventRate: 4000, basePressure: 0.01, atmPressure: 760,
                                    Scan, scanCycle);
            vents.Add(name, ventValve);
            pumps.Add(name, pump);

            return new VacuumChamber(name, pump, pumpValve, ventValve, pressure,
                                     new VacuumSetpoints(VacuumLimit: 0.1, AtmosphereLimit: 750,
                                                         PumpDownTimeout: TimeSpan.FromSeconds(5),
                                                         VentTimeout: TimeSpan.FromSeconds(5)));
        }

        private ProcessChamber Pm(string name, TransitionTimeouts timeouts)
        {
            SimValve gate = Valve($"{name}.Gate");
            gates.Add(name, gate);
            VacuumChamber chamber = Chamber(name);
            SimHeater heater = new SimHeater($"{name}.Heater", initTemperature: 25, rampRate: 500, tolerance: 1, Scan, scanCycle);
            SimValve[] gases = { Valve($"{name}.Gas1"), Valve($"{name}.Gas2"), Valve($"{name}.Gas3") };

            return new ProcessChamber(name, gate, chamber, heater, gases, mode, timeouts, clock, scanCycle);
        }

        // 장비 조립. 장치 → 모듈 → 장비 순서로 만들어야 스캔 순서가 맞는다
        private void Build(int slotCount)
        {
            TransitionTimeouts moduleTimeouts = new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(1));

            // 원점 0 = 로드 위치, 슬롯 n = 20 + (n-1) x 10 mm. 1000 mm/s라 슬롯 한 칸이 한 스캔
            lift = new SimServoAxis("LL.Lift", initPosition: 0, speed: 1000, minPosition: 0, maxPosition: 300,
                                        DeviceTimeout, Scan, clock, scanCycle);
            loadLock = new LoadLock("LL", Valve("LL.AtmGate"), Valve("LL.VacGate"), Chamber("LL"),
                                    lift, LiftSetpoints.Default, slotCount, mode, moduleTimeouts, clock, scanCycle);

            SimRobot robot = new SimRobot("TM.Robot", RobotState.Unknown, hasWafer: false, Working, DeviceTimeout, clock, scanCycle);
            tm = new TransferModule("TM", robot, Chamber("TM"), mode, moduleTimeouts, clock, scanCycle);

            pm1 = Pm("PM1", moduleTimeouts);
            pm2 = Pm("PM2", moduleTimeouts);

            tool = new ClusterTool("Tool", loadLock, tm, new[] { pm1, pm2 }, slotCount, mode,
                                   new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(3)), clock, scanCycle, history);
        }

        private Cassette Cassette => tool.Cassette!;

        private void RunUntil(Func<bool> condition, TimeSpan max)
        {
            TimeSpan elapsed = TimeSpan.Zero;
            while (!condition() && elapsed < max)
            {
                scanCycle.RunScans(Scan);
                elapsed += Scan;
            }
            Assert.True(condition(),
                $"조건 미충족. Tool={tool.State}/{tool.CurrentStep?.Name}, Lot={tool.LotState}, LL={loadLock.State}/{loadLock.CurrentStep?.Name}, " +
                $"TM={tm.State}/{tm.CurrentStep?.Name}, PM1={pm1.State}/{pm1.CurrentStep?.Name}, PM2={pm2.State}/{pm2.CurrentStep?.Name}, " +
                $"Processed={tool.Cassette?.Wafers.Count(w => w.State == WaferState.Processed)}, Fault={tool.Fault}");
        }

        // Abort → Home → Run. Run 뒤에는 LL 대기측 문이 열리고 투입을 기다린다
        private void StartTool()
        {
            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(3));
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(10));
            Assert.True(tool.Run());
            RunUntil(() => tool.LoadPermissive.IsAllowed && tool.CurrentStep?.Name == "랏 투입 대기", TimeSpan.FromSeconds(20));
        }

        // 투입 → 시작
        private void StartLot(LotJob job, string lotId = "LOT-T")
        {
            Assert.True(tool.LoadLot(lotId));
            Assert.Equal(LotState.Loaded, tool.LotState);
            Assert.Empty(tool.StartBlockedReasons(job));
            Assert.True(tool.StartLot(job));
            Assert.Equal(LotState.Running, tool.LotState);
        }

        private void RunLotToEnd(TimeSpan max) => RunUntil(() => tool.LotState == LotState.Completed && tool.State == OperationState.Idle, max);

        [Fact]
        public void OneWafer_GoesToChamber_Processed_ReturnsToCassette()
        {
            Build(slotCount: 5);
            StartTool();
            Assert.Null(tool.LotStartedAt);                             // 시작 전에는 랏 시간이 없다
            Assert.Null(tool.LotElapsed);
            DateTimeOffset startedAt = clock.Now;
            StartLot(TestLots.Job(1, TestLots.Process()));
            Assert.Equal(startedAt, tool.LotStartedAt);

            RunLotToEnd(TimeSpan.FromSeconds(60));
            TimeSpan took = tool.LotElapsed!.Value;
            Assert.True(took > TimeSpan.FromSeconds(1));
            scanCycle.RunScans(TimeSpan.FromSeconds(1));
            Assert.Equal(took, tool.LotElapsed);                        // 끝난 랏은 걸린 시간에서 멈춘다

            Wafer wafer = Cassette.Wafers[0];
            Assert.Equal(WaferState.Processed, wafer.State);
            Assert.Equal("PM1", wafer.ProcessedBy);
            Assert.Same(wafer, Cassette.Slots[0]);                      // 원래 슬롯으로 돌아옴
            Assert.Null(pm1.Wafer);
            Assert.Equal(1, pm1.ProcessCount);
            Assert.Equal(0, pm2.ProcessCount);
            Assert.Equal(ValveState.Opened, loadLock.AtmGate.State);    // 배출할 수 있게 벤트하고 문을 열어 둔다
            Assert.True(loadLock.Chamber.IsAtAtmosphere);
            Assert.Null(tool.Fault);

            LotRecord lot = Assert.Single(history.Lots);
            Assert.Equal("LOT-T", lot.LotId);
            Assert.Equal(LotResult.Completed, lot.Result);
            Assert.Equal(1, lot.ProcessedCount);
        }

        [Fact]
        public void TwentyFiveWafers_AllProcessed_UsingBothChambers()
        {
            Build(slotCount: 25);
            StartTool();
            StartLot(TestLots.Job(25, TestLots.Process()));

            RunLotToEnd(TimeSpan.FromSeconds(900));

            Assert.All(Cassette.Wafers, w => Assert.Equal(WaferState.Processed, w.State));
            Assert.True(Cassette.IsFull);
            Assert.Equal(25, pm1.ProcessCount + pm2.ProcessCount);
            Assert.True(pm1.ProcessCount > 0);                          // 두 PM이 나눠서 처리
            Assert.True(pm2.ProcessCount > 0);
            Assert.Equal(pm1.ProcessCount, Cassette.Wafers.Count(w => w.ProcessedBy == "PM1"));
            Assert.Equal(pm2.ProcessCount, Cassette.Wafers.Count(w => w.ProcessedBy == "PM2"));
            Assert.Equal(25, history.Wafers.Count);
            Assert.Null(tool.Fault);
        }

        // Run 직후 TM·PM이 펌핑하는 동안에도 LL 문이 열려 랏을 투입·시작할 수 있다. 웨이퍼 이송만 TM·PM 진공을 기다린다
        [Fact]
        public void Run_AcceptsLotWhileTransferModuleStillPumping_TransfersWaitForVacuum()
        {
            pumpRates["TM"] = 200;                                      // 대기압에서 진공까지 약 3.8초 (다른 챔버는 0.2초)
            Build(slotCount: 3);

            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(3));
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(10));
            Assert.True(tool.Run());

            // TM이 아직 펌핑 중인데 문이 열리고 투입·시작이 된다
            RunUntil(() => tool.LoadPermissive.IsAllowed && tool.CurrentStep?.Name == "랏 투입 대기", TimeSpan.FromSeconds(2));
            Assert.False(tm.Chamber.IsAtVacuum);
            StartLot(TestLots.Job(3, TestLots.Process()));

            // LL은 TM을 기다리지 않고 문을 닫아 펌핑하고, 장비는 첫 이송 앞에서 TM 진공을 기다린다
            RunUntil(() => tool.CurrentStep?.Name == "TM·PM 진공 대기", TimeSpan.FromSeconds(2));
            Assert.True(loadLock.Chamber.IsAtVacuum);
            Assert.False(tm.Chamber.IsAtVacuum);
            Assert.Equal(ValveState.Closed, loadLock.VacGate.State);
            Assert.All(Cassette.Wafers, w => Assert.Equal(WaferState.Unprocessed, w.State));

            // TM이 진공이 되기 전에는 LL 진공측 게이트가 열리지 않는다
            bool openedEarly = false;
            TimeSpan elapsed = TimeSpan.Zero;
            while (tool.LotState != LotState.Completed && elapsed < TimeSpan.FromSeconds(120))
            {
                scanCycle.RunScans(Scan);
                elapsed += Scan;
                if (loadLock.VacGate.State != ValveState.Closed && !tm.Chamber.IsAtVacuum) openedEarly = true;
            }

            Assert.Equal(LotState.Completed, tool.LotState);
            Assert.False(openedEarly);
            Assert.Null(tool.Fault);
            Assert.All(Cassette.Wafers, w => Assert.Equal(WaferState.Processed, w.State));
        }

        // 랏 단위 LL: 시작할 때 한 번 펌핑하고 끝날 때 한 번 벤트한다. 그 사이에는 계속 진공이다
        [Fact]
        public void LoadLock_PumpsOnceAtLotStart_VentsOnceAtLotEnd_StaysAtVacuumBetween()
        {
            Build(slotCount: 6);
            StartTool();
            StartLot(TestLots.Job(6, TestLots.Process()));

            int ventOpenings = 0;
            int doorClosings = 0;
            bool reachedVacuum = false;
            bool lostVacuumEarly = false;
            ValveState lastVent = vents["LL"].State;
            ValveState lastDoor = loadLock.AtmGate.State;

            TimeSpan elapsed = TimeSpan.Zero;
            while (tool.LotState != LotState.Completed && elapsed < TimeSpan.FromSeconds(300))
            {
                scanCycle.RunScans(Scan);
                elapsed += Scan;

                if (vents["LL"].State == ValveState.Opened && lastVent != ValveState.Opened) ventOpenings++;
                if (loadLock.AtmGate.State == ValveState.Closed && lastDoor != ValveState.Closed) doorClosings++;
                lastVent = vents["LL"].State;
                lastDoor = loadLock.AtmGate.State;

                if (loadLock.Chamber.IsAtVacuum) reachedVacuum = true;
                // 진공에 도달한 뒤로는, 웨이퍼가 남아 있는 동안 진공이 풀리면 안 된다
                if (reachedVacuum && !loadLock.Chamber.IsAtVacuum && !Cassette.IsComplete) lostVacuumEarly = true;
            }

            Assert.Equal(LotState.Completed, tool.LotState);
            Assert.Equal(1, ventOpenings);
            Assert.Equal(1, doorClosings);
            Assert.True(reachedVacuum);
            Assert.False(lostVacuumEarly);
            Assert.All(Cassette.Wafers, w => Assert.Equal(WaferState.Processed, w.State));
        }

        // 투입 → 시작 → 배출 조건과, 배출 뒤 다음 랏
        [Fact]
        public void LotCommands_FollowDoorAndLotState_AndNextLotRunsAfterUnload()
        {
            Build(slotCount: 5);
            ProcessRecipe process = TestLots.Process();

            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(3));
            Assert.False(tool.LoadLot("LOT-1"));                        // 문이 닫혀 있다
            Assert.Contains("LL 대기측 문 닫힘", tool.LoadPermissive.BlockedReasons);

            StartTool();
            Assert.Equal(OperationState.Idle, tool.State);              // 자동 운전 중, 랏 없음
            Assert.Equal("랏 투입 대기", tool.CurrentStep?.Name);
            Assert.False(tool.StartLot(TestLots.Job(2, process)));      // 카세트가 없다
            Assert.False(tool.UnloadLot());

            Assert.True(tool.LoadLot("LOT-1"));
            Assert.False(tool.LoadLot("LOT-2"));                        // 이미 카세트가 있다
            scanCycle.RunScans(Scan * 3);
            Assert.Equal("랏 시작 대기", tool.CurrentStep?.Name);

            Assert.True(tool.StartLot(TestLots.Job(2, process)));
            Assert.False(tool.StartLot(TestLots.Job(2, process)));      // 진행 중
            Assert.False(tool.UnloadLot());                             // 시작했으면 문이 아직 열려 있어도 꺼낼 수 없다
            RunUntil(() => tool.State == OperationState.Running && loadLock.AtmGate.State == ValveState.Closed, TimeSpan.FromSeconds(5));
            Assert.False(tool.UnloadLot());                             // 진행 중에는 꺼낼 수 없다
            Assert.Contains("랏 진행 중", tool.UnloadPermissive.BlockedReasons);

            RunLotToEnd(TimeSpan.FromSeconds(120));
            RunUntil(() => tool.CurrentStep?.Name == "랏 배출 대기", TimeSpan.FromSeconds(1));
            Assert.False(tool.StartLot(TestLots.Job(2, process)));      // 끝난 랏은 배출 먼저
            Assert.True(tool.UnloadLot());
            Assert.Equal(LotState.None, tool.LotState);
            Assert.Null(tool.Cassette);

            // 다음 랏: 장비를 세우지 않고 이어서
            Assert.True(tool.LoadLot("LOT-2"));
            Assert.True(tool.StartLot(TestLots.Job(new[] { 2, 4 }, process)));
            RunLotToEnd(TimeSpan.FromSeconds(120));
            Assert.Equal(new[] { 2, 4 }, Cassette.Wafers.Select(w => w.Id));
            Assert.All(Cassette.Wafers, w => Assert.Equal(WaferState.Processed, w.State));
            Assert.Null(Cassette.Slots[0]);                             // 레시피에 없는 슬롯은 빈 채로
            Assert.Equal(new[] { "LOT-1", "LOT-2" }, history.Lots.Select(lot => lot.LotId));
            Assert.Equal(4, pm1.ProcessCount + pm2.ProcessCount);
        }

        // Lot 레시피 검증: 시작할 때 걸러 내고 이유를 알려 준다
        [Fact]
        public void StartLot_RejectsInvalidRecipe_WithReasons()
        {
            Build(slotCount: 5);
            StartTool();
            Assert.True(tool.LoadLot("LOT-T"));
            ProcessRecipe process = TestLots.Process();

            // Process 레시피가 묶음에 없다
            LotJob missing = new LotJob(new LotRecipe("Lot", new[] { new LotSlot(1, "Nope") }), new Dictionary<string, ProcessRecipe>());
            Assert.Contains("슬롯 1: Process 레시피 'Nope' 없음", tool.StartBlockedReasons(missing));
            Assert.False(tool.StartLot(missing));

            // 슬롯 번호가 카세트를 벗어난다, 없는 챔버를 지정했다
            LotJob outOfRange = TestLots.Job(new[] { 1, 6 }, process);
            Assert.Contains("슬롯 6: 카세트는 5칸", tool.StartBlockedReasons(outOfRange));
            LotJob wrongChamber = TestLots.Job(1, process, _ => "PM9");
            Assert.Contains("슬롯 1: 챔버 'PM9' 없음", tool.StartBlockedReasons(wrongChamber));

            // 가스 밸브 수가 챔버와 다르다
            ProcessRecipe twoGas = process with { Steps = new[] { new ProcessStep(new[] { true, false }, TimeSpan.FromSeconds(1)) } };
            Assert.Contains(tool.StartBlockedReasons(TestLots.Job(1, twoGas)), reason => reason.Contains("가스 2개"));

            // 웨이퍼가 한 장도 없다
            Assert.Contains("웨이퍼가 있는 슬롯이 없음", tool.StartBlockedReasons(TestLots.Job(0, process)));

            Assert.Equal(LotState.Loaded, tool.LotState);               // 거부되면 상태는 그대로
            Assert.Empty(tool.Cassette!.Wafers);
        }

        // 챔버 지정: 지정된 웨이퍼는 그 챔버에서만, 자동은 비는 챔버에서
        [Fact]
        public void DesignatedChamber_WafersProcessedOnlyThere()
        {
            Build(slotCount: 6);
            StartTool();
            // 1~3번은 PM2 지정, 4~6번은 자동
            StartLot(TestLots.Job(6, TestLots.Process(), slot => slot <= 3 ? "PM2" : null));

            RunLotToEnd(TimeSpan.FromSeconds(300));

            Assert.All(Cassette.Wafers.Where(w => w.Id <= 3), w => Assert.Equal("PM2", w.ProcessedBy));
            Assert.All(Cassette.Wafers, w => Assert.Equal(WaferState.Processed, w.State));
            Assert.True(pm1.ProcessCount > 0);                          // 자동 웨이퍼는 비어 있는 PM1도 쓴다
            Assert.Equal(6, pm1.ProcessCount + pm2.ProcessCount);
        }

        // 로봇은 상하 축이 없다. 로봇이 LL에 들어가 있는 동안에는 항상 그 웨이퍼의 슬롯이 로봇 높이에 맞춰져 있고 Z축은 서 있어야 한다
        [Fact]
        public void Transfers_LoadLockIndexesSlotBeforeRobotEnters_AndLiftHoldsStillMeanwhile()
        {
            Build(slotCount: 6);
            RobotStation ll = new RobotStation("LL");
            List<int> visited = new();
            List<string> violations = new();
            int? pickedFrom = null;                                     // 로봇이 빈손으로 LL에 들어갔을 때 맞춰져 있던 슬롯
            scanCycle.Register(() =>
            {
                if (tm.Robot.Target != ll) return;

                int? slot = loadLock.SlotAtTransferLevel;
                if (slot is null) { violations.Add("슬롯 위치가 아닌데 로봇이 LL에 있음"); return; }
                if (!lift.StandStill) violations.Add("로봇이 LL에 있는데 Z축이 움직임");
                if (lift.MovePermissive.IsAllowed) violations.Add("로봇이 LL에 있는데 Z축 이동이 허용됨");
                if (visited.Count == 0 || visited[^1] != slot.Value) visited.Add(slot.Value);
                if (!tm.Robot.HasWafer) pickedFrom = slot;
            });
            StartTool();
            Assert.Contains("LL.Lift 슬롯 위치 아님", tm.Robot.AccessPermissive(ll).BlockedReasons);     // 로드 위치에서는 로봇이 못 들어온다

            StartLot(TestLots.Job(new[] { 2, 4, 5 }, TestLots.Process()));
            RunUntil(() => tool.CarriedWafer is not null, TimeSpan.FromSeconds(30));
            Assert.Equal(2, tool.CarriedWafer!.Id);                     // 아래 슬롯부터
            Assert.Equal(2, pickedFrom);                                // 2번 슬롯을 맞춰 놓고 집었다

            RunLotToEnd(TimeSpan.FromSeconds(120));

            Assert.Empty(violations);
            Assert.Equal(new[] { 2, 4, 5 }, visited.Distinct().OrderBy(slot => slot));   // 웨이퍼가 있는 슬롯만 다녀갔다
            Assert.All(Cassette.Wafers, wafer => Assert.Same(wafer, Cassette.Slots[wafer.Id - 1]));   // 전부 자기 슬롯으로 돌아왔다
            Assert.True(loadLock.AtLoadPosition);                       // 랏이 끝나면 로드 위치로 내려 문을 연다
            Assert.Equal(ValveState.Opened, loadLock.AtmGate.State);
            Assert.Null(tool.Fault);
        }

        // Z축 고장: LL이 서고 장비가 Abort한다. 조치 후 Home(원점 복귀) → Run으로 웨이퍼를 회수한다
        [Fact]
        public void LiftNoResponse_ToolAborts_AfterClear_HomeAndRunRecoverWafers()
        {
            Build(slotCount: 5);
            StartTool();
            StartLot(TestLots.Job(3, TestLots.Process()));
            RunUntil(() => pm1.Wafer is not null, TimeSpan.FromSeconds(30));    // 1번이 PM1에 들어갔다. 다음은 2번 슬롯으로 Z 이동

            lift.RespondsToCommand = false;
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(30));
            Assert.Equal("LL.Lift", tool.Fault!.Source);
            Assert.True(tool.Recovering);

            lift.RespondsToCommand = true;
            tool.ClearFault();
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(10));
            Assert.Equal(AxisState.Ready, lift.State);
            Assert.True(tool.Run());
            RunLotToEnd(TimeSpan.FromSeconds(60));

            Assert.True(Cassette.IsFull);
            Assert.False(tm.Robot.HasWafer);
            Assert.Equal(LotResult.Aborted, Assert.Single(history.Lots).Result);
            Assert.Null(tool.Fault);
        }

        // 웨이퍼마다 자기 Process 레시피(시작 시점 버전)로 공정하고 이력에 남긴다
        [Fact]
        public void EachWafer_UsesItsOwnProcessRecipe()
        {
            Build(slotCount: 5);
            StartTool();
            ProcessRecipe low = TestLots.Process("Low", version: 2) with { Temperature = 150 };
            ProcessRecipe high = TestLots.Process("High", version: 5) with { Temperature = 250 };
            LotRecipe recipe = new LotRecipe("Mixed", new[] { new LotSlot(1, "Low", "PM1"), new LotSlot(2, "High", "PM2") }, Version: 3);
            StartLot(new LotJob(recipe, new Dictionary<string, ProcessRecipe> { ["Low"] = low, ["High"] = high }));

            RunLotToEnd(TimeSpan.FromSeconds(120));

            WaferProcessRecord first = history.Wafers.Single(r => r.WaferId == 1);
            WaferProcessRecord second = history.Wafers.Single(r => r.WaferId == 2);
            Assert.Equal(("Low", 2, "PM1"), (first.RecipeName, first.RecipeVersion, first.Chamber));
            Assert.Equal(("High", 5, "PM2"), (second.RecipeName, second.RecipeVersion, second.Chamber));
            Assert.Equal(150, pm1.Heater.Target);
            Assert.Equal(250, pm2.Heater.Target);

            LotRecord lot = Assert.Single(history.Lots);
            Assert.Equal(("Mixed", 3, 2, 2), (lot.RecipeName, lot.RecipeVersion, lot.WaferCount, lot.ProcessedCount));
        }

        // 모듈 Fault: 고장 난 모듈만 먼저 서고, 공정 중이던 PM은 공정을 마친 뒤 장비 전체가 선다.
        // 조치 후 다시 Run하면 장비 안의 웨이퍼를 카세트로 회수하고 랏을 끝낸다(남은 웨이퍼는 공정하지 않는다)
        [Fact]
        public void ValveNoResponse_FaultedModuleAborts_OtherChamberFinishesProcess_ThenToolAborts_AndRunRecoversWafers()
        {
            Build(slotCount: 5);
            StartTool();
            StartLot(TestLots.Job(5, TestLots.Process(holdSeconds: 3)));

            // 첫 웨이퍼가 PM1에서 공정을 시작하면, 둘째 웨이퍼를 받을 PM2의 게이트를 무응답으로 만든다
            RunUntil(() => pm1.ProcessRequested, TimeSpan.FromSeconds(30));
            gates["PM2"].RespondsToCommand = false;

            RunUntil(() => tool.Fault is not null, TimeSpan.FromSeconds(5));
            Assert.Equal("PM2.Gate", tool.Fault!.Source);
            Assert.Equal(ValveFault.OpenTimeout, tool.Fault.Code);
            Assert.True(pm1.ProcessRequested);                          // PM1은 아직 공정 중
            Assert.Equal(OperationState.Running, pm1.State);            // 다른 모듈 고장으로 멈추지 않는다

            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(10));

            Assert.Equal(1, pm1.ProcessCount);                          // 하던 공정은 끝내고 정지
            Assert.NotNull(pm1.Wafer);                                  // 웨이퍼는 PM1 안에 남아 있다
            Assert.Equal(WaferState.Processed, pm1.Wafer!.State);
            Assert.Equal(OperationState.Aborted, loadLock.State);
            Assert.Equal(OperationState.Aborted, tm.State);
            Assert.Equal(OperationState.Aborted, pm1.State);
            Assert.Equal(OperationState.Aborted, pm2.State);
            Assert.Equal(4, Cassette.Slots.Count(w => w is not null));  // 나머지 4매는 카세트에 그대로
            Assert.Equal(LotState.Running, tool.LotState);              // 랏은 아직 끝나지 않았다
            Assert.True(tool.Recovering);                               // 다음 Run은 회수다
            Assert.False(tool.Home());                                  // Fault 해제 전에는 Home 거부

            // 조치 후 다시 기동하면 PM1의 웨이퍼를 회수하고 랏을 끝낸다
            gates["PM2"].RespondsToCommand = true;
            tool.ClearFault();
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(10));
            Assert.True(tool.Run());
            RunLotToEnd(TimeSpan.FromSeconds(60));

            Assert.True(Cassette.IsFull);
            Assert.Null(pm1.Wafer);
            Assert.Equal(1, pm1.ProcessCount + pm2.ProcessCount);       // 남은 웨이퍼는 공정하지 않았다
            Assert.Equal(4, Cassette.Wafers.Count(w => w.State == WaferState.Unprocessed));
            LotRecord lot = Assert.Single(history.Lots);
            Assert.Equal((LotResult.Aborted, 5, 1), (lot.Result, lot.WaferCount, lot.ProcessedCount));
            Assert.False(tool.Recovering);
            Assert.True(loadLock.Chamber.IsAtAtmosphere);               // 벤트하고 문을 열어 배출을 기다린다

            // 배출하면 다음 랏을 받을 수 있다
            Assert.True(tool.UnloadLot());
            StartLot(TestLots.Job(1, TestLots.Process()), lotId: "LOT-2");
            RunLotToEnd(TimeSpan.FromSeconds(60));
            Assert.Equal(LotResult.Completed, history.Lots[1].Result);
        }

        // 공정 중에 Abort하면 그 웨이퍼는 중단으로 남는다. 다시 기동하면 웨이퍼를 전부 회수하고 랏을 중단 결과로 끝낸다
        [Fact]
        public void AbortDuringProcess_WaferAborted_RunRecoversWafers_LotEndsAsAborted()
        {
            Build(slotCount: 5);
            StartTool();
            StartLot(TestLots.Job(3, TestLots.Process(holdSeconds: 3)));

            RunUntil(() => pm1.ProcessRequested && pm1.Heater.State == HeaterState.AtTarget, TimeSpan.FromSeconds(30));
            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted && tm.Robot.State != RobotState.Moving, TimeSpan.FromSeconds(10));

            Wafer aborted = pm1.Wafer!;
            Assert.Equal(WaferState.Aborted, aborted.State);
            Assert.Equal(WaferResult.Aborted, history.Wafers.Single(r => r.WaferId == aborted.Id).Result);
            Assert.False(tool.UnloadPermissive.IsAllowed);              // 웨이퍼가 장비 안에 있어 꺼낼 수 없다

            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(10));
            Assert.True(tool.Run());
            RunLotToEnd(TimeSpan.FromSeconds(60));

            Assert.True(Cassette.IsFull);
            Assert.False(tm.Robot.HasWafer);
            Assert.Equal(WaferState.Aborted, aborted.State);            // 다시 공정하지 않는다
            Assert.Equal(0, pm1.ProcessCount + pm2.ProcessCount);       // 남은 웨이퍼도 공정하지 않는다
            LotRecord lot = Assert.Single(history.Lots);
            Assert.Equal((LotResult.Aborted, 3, 0), (lot.Result, lot.WaferCount, lot.ProcessedCount));
        }

        // 로봇이 웨이퍼를 든 채 멈춘 경우: 장비가 그 웨이퍼를 알고 있으므로 다시 Run하면 원래 슬롯에 내려놓는다
        [Fact]
        public void AbortWhileRobotCarriesWafer_RunPutsItBackInItsSlot()
        {
            Build(slotCount: 5);
            StartTool();
            StartLot(TestLots.Job(new[] { 2, 4 }, TestLots.Process()));

            RunUntil(() => tm.Robot.HasWafer, TimeSpan.FromSeconds(30));
            Wafer carried = tool.CarriedWafer!;
            Assert.Equal(2, carried.Id);
            Assert.Null(Cassette.Slots[1]);                             // 집는 순간 슬롯에서 빠진다
            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted && tm.Robot.State != RobotState.Moving, TimeSpan.FromSeconds(10));

            // 내려놓기까지 갔으면(PM 안) PM에서, 아니면 로봇 위에서 회수된다. 어느 쪽이든 장부에 남아 있다
            Assert.True(tool.CarriedWafer == carried || pm1.Wafer == carried || pm2.Wafer == carried);
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(10));
            Assert.Empty(tool.RunBlockedReasons);
            Assert.True(tool.Run());
            RunLotToEnd(TimeSpan.FromSeconds(60));

            Assert.False(tm.Robot.HasWafer);
            Assert.Null(tool.CarriedWafer);
            Assert.Same(carried, Cassette.Slots[1]);
            Assert.True(Cassette.IsFull);
            Assert.Equal(WaferState.Unprocessed, carried.State);
            Assert.Equal(LotResult.Aborted, Assert.Single(history.Lots).Result);
        }

        // 로봇이 집으러 들어간 도중에 멈춘 경우: 집었는지는 다시 Run할 때 로봇의 HasWafer로 가린다
        [Fact]
        public void AbortDuringPick_RobotFinishesPick_RunResolvesAndRecovers()
        {
            Build(slotCount: 5);
            StartTool();
            StartLot(TestLots.Job(1, TestLots.Process()));

            RunUntil(() => tm.Robot.State == RobotState.Moving, TimeSpan.FromSeconds(30));
            Assert.False(tm.Robot.HasWafer);
            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted && tm.Robot.State == RobotState.Ready, TimeSpan.FromSeconds(10));

            Assert.True(tm.Robot.HasWafer);                             // 로봇은 하던 Pick을 끝냈다
            Assert.NotNull(Cassette.Slots[0]);                          // 장부는 아직 슬롯에 있다고 적혀 있다
            Assert.False(tool.UnloadPermissive.IsAllowed);              // 확인되지 않은 이송이 있어 꺼낼 수 없다

            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(10));
            Assert.True(tool.Run());
            RunLotToEnd(TimeSpan.FromSeconds(60));

            Assert.False(tm.Robot.HasWafer);
            Assert.True(Cassette.IsFull);
            Assert.Equal(WaferState.Unprocessed, Cassette.Wafers[0].State);
        }

        // 데이터 리셋: 장비가 선 상태(Aborted)에서만. 랏·웨이퍼 장부를 비우고 진행 중이던 랏은 중단으로 기록한다
        [Fact]
        public void ResetLotData_OnlyWhenAborted_ClearsLotAndWafers()
        {
            Build(slotCount: 5);
            StartTool();
            StartLot(TestLots.Job(3, TestLots.Process(holdSeconds: 3)));

            RunUntil(() => pm1.ProcessRequested, TimeSpan.FromSeconds(30));
            Assert.False(tool.ResetLotData());                          // 운전 중에는 안 된다
            Assert.Contains("장비가 Aborted 상태가 아님 (Abort 먼저)", tool.ResetPermissive.BlockedReasons);

            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted && tm.Robot.State != RobotState.Moving, TimeSpan.FromSeconds(10));
            Assert.True(tool.ResetLotData());

            Assert.Equal(LotState.None, tool.LotState);
            Assert.Null(tool.Cassette);
            Assert.Null(pm1.Wafer);
            Assert.Null(pm2.Wafer);
            Assert.Null(tool.CarriedWafer);
            Assert.False(tool.Recovering);
            Assert.Equal(LotResult.Aborted, Assert.Single(history.Lots).Result);
            Assert.False(tool.ResetLotData());                          // 지울 것이 없다
            Assert.Contains("지울 랏·웨이퍼 데이터 없음", tool.ResetPermissive.BlockedReasons);

            // 로봇이 웨이퍼를 들고 있지 않으면 바로 새 랏을 돌릴 수 있다
            if (tm.Robot.HasWafer) ((SimRobot)tm.Robot).RemoveWafer();  // 운전자가 손으로 꺼냈다
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(10));
            Assert.True(tool.Run());
            RunUntil(() => tool.LoadPermissive.IsAllowed, TimeSpan.FromSeconds(30));
            StartLot(TestLots.Job(1, TestLots.Process()), lotId: "LOT-2");
            RunLotToEnd(TimeSpan.FromSeconds(60));
            Assert.Equal(LotResult.Completed, history.Lots[1].Result);
        }

        [Fact]
        public void FaultDuringHoming_ToolAborts_AndHomesAgainAfterClear()
        {
            Build(slotCount: 1);
            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(3));

            pumps["LL"].RespondsToCommand = false;                      // LL 홈 중 펌프 기동이 응답하지 않는다
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(10));

            Assert.NotNull(tool.Fault);
            Assert.Equal("LL.Pump", tool.Fault.Source);
            Assert.False(tool.Home());                                  // Fault 해제 전에는 거부

            pumps["LL"].RespondsToCommand = true;
            tool.ClearFault();
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(10));
            Assert.Null(tool.Fault);
        }

        [Fact]
        public void Stop_ReturnsWafersInFlight_ThenStopsAllModules_AndRunResumesLot()
        {
            Build(slotCount: 8);
            StartTool();
            StartLot(TestLots.Job(8, TestLots.Process()));

            // 웨이퍼 3매가 끝났을 때 사이클 스톱
            RunUntil(() => Cassette.Wafers.Count(w => w.State == WaferState.Processed) >= 3, TimeSpan.FromSeconds(200));
            Assert.True(tool.Stop());

            RunUntil(() => tool.State == OperationState.Stopped, TimeSpan.FromSeconds(60));

            Assert.True(Cassette.IsFull);                               // 밖에 나와 있던 웨이퍼는 전부 회수
            Assert.False(Cassette.IsComplete);
            Assert.True(Cassette.HasUnprocessed);                       // 새 웨이퍼는 더 넣지 않았다
            Assert.DoesNotContain(Cassette.Wafers, w => w.State == WaferState.Processing);
            Assert.Null(pm1.Wafer);
            Assert.Null(pm2.Wafer);
            Assert.Equal(OperationState.Stopped, loadLock.State);
            Assert.Equal(OperationState.Stopped, tm.State);
            Assert.Equal(OperationState.Stopped, pm1.State);
            Assert.Equal(OperationState.Stopped, pm2.State);
            Assert.Equal(LotState.Running, tool.LotState);              // 랏은 끝나지 않았다
            Assert.True(loadLock.Chamber.IsAtVacuum);                   // LL은 진공인 채로 기다린다
            Assert.Empty(history.Lots);
            Assert.Null(tool.Fault);

            // 다시 Run하면 남은 웨이퍼를 이어서 처리한다
            Assert.True(tool.Run());
            RunLotToEnd(TimeSpan.FromSeconds(300));
            Assert.All(Cassette.Wafers, w => Assert.Equal(WaferState.Processed, w.State));
            Assert.Equal(8, pm1.ProcessCount + pm2.ProcessCount);
        }
        #endregion
    }
}
