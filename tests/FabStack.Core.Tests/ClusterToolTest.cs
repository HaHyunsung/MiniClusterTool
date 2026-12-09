using System;
using System.Collections.Generic;
using System.Linq;
using FabStack.Core;
using FabStack.Cluster;

namespace FabStack.Core.Tests
{
    // 장비 전체(LL 1 + TM 1 + PM 2)를 가짜 장치로 조립해 웨이퍼 흐름을 검증한다.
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

        private LoadLock loadLock = null!;
        private TransferModule tm = null!;
        private ProcessChamber pm1 = null!;
        private ProcessChamber pm2 = null!;
        private Cassette cassette = null!;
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
                                    pumpRate: 4000, ventRate: 4000, basePressure: 0.01, atmPressure: 760,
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
            VacuumChamber chamber = Chamber(name);
            SimHeater heater = new SimHeater($"{name}.Heater", initTemperature: 25, rampRate: 500, tolerance: 1, Scan, scanCycle);
            SimValve[] gases = { Valve($"{name}.Gas1"), Valve($"{name}.Gas2"), Valve($"{name}.Gas3") };

            return new ProcessChamber(name, gate, chamber, heater, gases, mode, timeouts, clock, scanCycle);
        }

        // 장비 조립. 장치 → 모듈 → 장비 순서로 만들어야 스캔 순서가 맞는다
        private void Build(int waferCount, TimeSpan holdTime)
        {
            TransitionTimeouts moduleTimeouts = new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(1));

            loadLock = new LoadLock("LL", Valve("LL.AtmGate"), Valve("LL.VacGate"), Chamber("LL"), mode, moduleTimeouts, clock, scanCycle);

            SimRobot robot = new SimRobot("TM.Robot", RobotState.Unknown, hasWafer: false, Working, DeviceTimeout, clock, scanCycle);
            tm = new TransferModule("TM", robot, Chamber("TM"), mode, moduleTimeouts, clock, scanCycle);

            pm1 = Pm("PM1", moduleTimeouts);
            pm2 = Pm("PM2", moduleTimeouts);

            cassette = new Cassette(waferCount);
            ProcessRecipe recipe = new ProcessRecipe("Test", Temperature: 200, GasOpen: new[] { true, false, true },
                                                     HoldTime: holdTime, RampTimeout: TimeSpan.FromSeconds(2));

            tool = new ClusterTool("Tool", loadLock, tm, new[] { pm1, pm2 }, cassette, recipe, mode,
                                   new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(3)), clock, scanCycle);
        }

        private void RunUntil(Func<bool> condition, TimeSpan max)
        {
            TimeSpan elapsed = TimeSpan.Zero;
            while (!condition() && elapsed < max)
            {
                scanCycle.RunScans(Scan);
                elapsed += Scan;
            }
            Assert.True(condition(),
                $"조건 미충족. Tool={tool.State}/{tool.CurrentStep?.Name}, LL={loadLock.State}/{loadLock.CurrentStep?.Name}, " +
                $"TM={tm.State}/{tm.CurrentStep?.Name}, PM1={pm1.State}/{pm1.CurrentStep?.Name}, PM2={pm2.State}/{pm2.CurrentStep?.Name}, " +
                $"Processed={cassette.Wafers.Count(w => w.State == WaferState.Processed)}, Fault={tool.Fault}");
        }

        // Abort → Home → Run
        private void StartTool()
        {
            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(3));
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(10));
            Assert.True(tool.Run());
        }

        [Fact]
        public void OneWafer_GoesToChamber_Processed_ReturnsToCassette()
        {
            Build(waferCount: 1, holdTime: TimeSpan.FromMilliseconds(300));
            StartTool();

            RunUntil(() => cassette.IsComplete && tool.State == OperationState.Idle, TimeSpan.FromSeconds(60));

            Wafer wafer = cassette.Wafers[0];
            Assert.Equal(WaferState.Processed, wafer.State);
            Assert.Equal("PM1", wafer.ProcessedBy);
            Assert.Same(wafer, cassette.Slots[0]);                      // 원래 슬롯으로 돌아옴
            Assert.Null(loadLock.Wafer);
            Assert.Null(pm1.Wafer);
            Assert.Equal(1, pm1.ProcessCount);
            Assert.Equal(0, pm2.ProcessCount);
            Assert.Null(tool.Fault);
        }

        [Fact]
        public void TwentyFiveWafers_AllProcessed_UsingBothChambers()
        {
            Build(waferCount: 25, holdTime: TimeSpan.FromMilliseconds(300));
            StartTool();

            RunUntil(() => cassette.IsComplete && tool.State == OperationState.Idle, TimeSpan.FromSeconds(900));

            Assert.All(cassette.Wafers, w => Assert.Equal(WaferState.Processed, w.State));
            Assert.True(cassette.IsFull);
            Assert.Equal(25, pm1.ProcessCount + pm2.ProcessCount);
            Assert.True(pm1.ProcessCount > 0);                          // 두 PM이 나눠서 처리
            Assert.True(pm2.ProcessCount > 0);
            Assert.Equal(pm1.ProcessCount, cassette.Wafers.Count(w => w.ProcessedBy == "PM1"));
            Assert.Equal(pm2.ProcessCount, cassette.Wafers.Count(w => w.ProcessedBy == "PM2"));
            Assert.Null(tool.Fault);
        }

        [Fact]
        public void ValveNoResponse_FaultedModuleAborts_OtherChamberFinishesProcess_ThenToolAborts()
        {
            Build(waferCount: 25, holdTime: TimeSpan.FromSeconds(3));
            StartTool();

            // 첫 웨이퍼가 PM1에서 공정을 시작하면, 둘째 웨이퍼를 넣으려는 LL의 벤트 밸브를 무응답으로 만든다
            RunUntil(() => pm1.ProcessRequested, TimeSpan.FromSeconds(30));
            vents["LL"].RespondsToCommand = false;

            RunUntil(() => tool.Fault is not null, TimeSpan.FromSeconds(5));
            Assert.Equal("LL.Vent", tool.Fault!.Source);
            Assert.Equal(ValveFault.OpenTimeout, tool.Fault.Code);
            Assert.True(pm1.ProcessRequested);                          // PM1은 아직 공정 중
            Assert.Equal(OperationState.Running, pm1.State);            // 다른 모듈 고장으로 멈추지 않는다

            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(10));

            Assert.Equal(1, pm1.ProcessCount);                          // 하던 공정은 끝내고 정지
            Assert.NotNull(pm1.Wafer);                                  // 웨이퍼는 PM1 안에 남아 있다
            Assert.Equal(OperationState.Aborted, loadLock.State);
            Assert.Equal(OperationState.Aborted, tm.State);
            Assert.Equal(OperationState.Aborted, pm1.State);
            Assert.Equal(OperationState.Aborted, pm2.State);
            Assert.Equal(24, cassette.Slots.Count(w => w is not null)); // 나머지 24매는 카세트에 그대로
            Assert.False(tool.Home());                                  // Fault 해제 전에는 Home 거부
        }

        [Fact]
        public void FaultDuringHoming_ToolAborts_AndHomesAgainAfterClear()
        {
            Build(waferCount: 1, holdTime: TimeSpan.FromMilliseconds(300));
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
        public void Stop_ReturnsWafersInFlight_ThenStopsAllModules()
        {
            Build(waferCount: 25, holdTime: TimeSpan.FromMilliseconds(300));
            StartTool();

            // 웨이퍼 3매가 끝났을 때 사이클 스톱
            RunUntil(() => cassette.Wafers.Count(w => w.State == WaferState.Processed) >= 3, TimeSpan.FromSeconds(200));
            Assert.True(tool.Stop());

            RunUntil(() => tool.State == OperationState.Stopped, TimeSpan.FromSeconds(60));

            Assert.True(cassette.IsFull);                               // 밖에 나와 있던 웨이퍼는 전부 회수
            Assert.False(cassette.IsComplete);
            Assert.True(cassette.HasUnprocessed);                       // 새 웨이퍼는 더 넣지 않았다
            Assert.DoesNotContain(cassette.Wafers, w => w.State == WaferState.Processing);
            Assert.Null(loadLock.Wafer);
            Assert.Null(pm1.Wafer);
            Assert.Null(pm2.Wafer);
            Assert.Equal(OperationState.Stopped, loadLock.State);
            Assert.Equal(OperationState.Stopped, tm.State);
            Assert.Equal(OperationState.Stopped, pm1.State);
            Assert.Equal(OperationState.Stopped, pm2.State);
            Assert.Null(tool.Fault);
        }
        #endregion
    }
}
