using System;
using FabStack.Core;
using FabStack.Cluster;

namespace FabStack.Core.Tests
{
    // 스캔 순서: 장치(게이트 2, 로봇, 챔버 장치 4) → 물리 모델 → 상태머신 → 모듈
    // 게이트는 원래 LL/PM이 소유하지만 여기서는 테스트가 직접 여닫는다(핸드셰이크는 시퀀스 엔진 단계)
    public class TransferModuleTest
    {
        #region Fields
        private static readonly RobotStation LL = new("LL");
        private static readonly RobotStation PM1 = new("PM1");

        private readonly FakeClock clock;
        private readonly FakeScanCycle scanCycle;
        private readonly FakeValve llGate;
        private readonly FakeValve pmGate;
        private readonly FakeRobot robot;
        private readonly FakePump pump;
        private readonly FakeValve pumpValve;
        private readonly FakeValve ventValve;
        private readonly FakeAnalogSensor pressure;
        private readonly FakeVacuumModel physics;
        private readonly VacuumChamber chamber;
        private readonly ModeSelector mode;
        private readonly TransferModule tm;
        #endregion

        #region Constructor
        public TransferModuleTest()
        {
            TimeSpan scan = TimeSpan.FromMilliseconds(10);
            TimeSpan working = TimeSpan.FromMilliseconds(100);
            TimeSpan deviceTimeout = TimeSpan.FromSeconds(1);

            clock = new FakeClock();
            scanCycle = new FakeScanCycle(clock, scan);

            llGate = new FakeValve("LL.VacGate", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            pmGate = new FakeValve("PM1.Gate", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            robot = new FakeRobot("TM.Robot", RobotState.Unknown, hasWafer: false, working, deviceTimeout, clock, scanCycle);
            pump = new FakePump("TM.Pump", PumpState.Stopped, working, deviceTimeout, clock, scanCycle);
            pumpValve = new FakeValve("TM.PumpValve", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            ventValve = new FakeValve("TM.Vent", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            pressure = new FakeAnalogSensor("TM.Pressure", 760, -1, 1000, scanCycle);
            physics = new FakeVacuumModel(pressure, pump, pumpValve, ventValve,
                                          pumpRate: 400, ventRate: 400, basePressure: 0.01, atmPressure: 760,
                                          scan, scanCycle);

            chamber = new VacuumChamber("TM", pump, pumpValve, ventValve, pressure,
                                        new VacuumSetpoints(VacuumLimit: 0.1, AtmosphereLimit: 750,
                                                            PumpDownTimeout: TimeSpan.FromSeconds(5),
                                                            VentTimeout: TimeSpan.FromSeconds(5)));

            mode = new ModeSelector(OperationMode.Auto);
            tm = new TransferModule("TM", robot, chamber, mode,
                                    new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(1)), clock, scanCycle);

            // 조립 코드가 하는 일: 게이트마다 모듈 간 인터락 연결
            ClusterInterlocks.ConnectGate(tm, LL, llGate);
            ClusterInterlocks.ConnectGate(tm, PM1, pmGate);
        }
        #endregion

        #region Methods
        private void RunUntil(Func<bool> condition, TimeSpan max)
        {
            TimeSpan scan = TimeSpan.FromMilliseconds(10);
            TimeSpan elapsed = TimeSpan.Zero;
            while (!condition() && elapsed < max)
            {
                scanCycle.RunScans(scan);
                elapsed += scan;
            }
            Assert.True(condition(),
                $"조건 미충족. State={tm.State}, Step={tm.CurrentStep?.Name}, P={chamber.Pressure:F2}, " +
                $"Robot={robot.State}, HasWafer={robot.HasWafer}, LLGate={llGate.State}, PMGate={pmGate.State}, Fault={tm.Fault}");
        }

        private void ToHomed()
        {
            Assert.True(tm.Abort());
            RunUntil(() => tm.State == OperationState.Aborted, TimeSpan.FromSeconds(1));
            Assert.True(tm.Home());
            RunUntil(() => tm.State == OperationState.Homed, TimeSpan.FromSeconds(2));
        }

        // Run → 펌핑 완료 → 요청 대기(Idle)까지
        private void ToIdleAtVacuum()
        {
            ToHomed();
            Assert.True(tm.Run());
            RunUntil(() => chamber.IsAtVacuum && tm.State == OperationState.Idle, TimeSpan.FromSeconds(6));
        }

        [Fact]
        public void Home_HomesRobot_StartsPump_DoesNotPumpDown()
        {
            ToHomed();

            Assert.Equal(RobotState.Ready, robot.State);
            Assert.Equal(PumpState.Running, pump.State);
            Assert.True(chamber.IsIsolated);
            Assert.True(chamber.IsAtAtmosphere);                        // 펌핑은 Auto에서
            Assert.True(tm.StandStill);

            Assert.False(llGate.Open());                                // TM이 진공이 아니면 게이트를 열 수 없다
            Assert.Contains("TM 진공 아님", llGate.OpenPermissive.BlockedReasons);
        }

        [Fact]
        public void Run_PumpsDownToVacuum_ThenIdle()
        {
            ToHomed();

            Assert.True(tm.Run());
            RunUntil(() => tm.State == OperationState.Running, TimeSpan.FromMilliseconds(100));
            RunUntil(() => chamber.IsAtVacuum, TimeSpan.FromSeconds(5));
            RunUntil(() => tm.State == OperationState.Idle, TimeSpan.FromMilliseconds(100));

            Assert.Equal(ValveState.Opened, pumpValve.State);           // 진공 유지
            Assert.Equal(ValveState.Closed, ventValve.State);
            Assert.Null(tm.Fault);
        }

        [Fact]
        public void Transfer_WaitsUntilGateOpened_ThenPicks()
        {
            ToIdleAtVacuum();

            Assert.True(tm.RequestTransfer(LL, PM1));
            scanCycle.RunScans(TimeSpan.FromMilliseconds(300));

            Assert.Equal(OperationState.Running, tm.State);
            Assert.Equal("LL 진입 허용 대기", tm.CurrentStep?.Name);      // 게이트가 닫혀 있어 대기
            Assert.Equal(RobotState.Ready, robot.State);

            Assert.True(llGate.Open());
            RunUntil(() => robot.HasWafer, TimeSpan.FromSeconds(1));

            Assert.Null(tm.Fault);
        }

        [Fact]
        public void Transfer_PicksFromSource_PlacesToDestination_ThenIdle()
        {
            ToIdleAtVacuum();
            Assert.True(llGate.Open());
            Assert.True(pmGate.Open());

            Assert.True(tm.RequestTransfer(LL, PM1));
            Assert.False(tm.RequestTransfer(PM1, LL));                  // 처리 중엔 새 요청 거부
            RunUntil(() => robot.HasWafer, TimeSpan.FromSeconds(1));
            RunUntil(() => !robot.HasWafer && tm.State == OperationState.Idle, TimeSpan.FromSeconds(1));

            Assert.False(tm.TransferRequested);
            Assert.Equal(RobotState.Ready, robot.State);
            Assert.Null(robot.Target);
            Assert.Null(tm.Fault);
        }

        [Fact]
        public void Interlock_GateCloseRejected_WhileRobotInside()
        {
            ToIdleAtVacuum();
            Assert.True(llGate.Open());
            RunUntil(() => llGate.State == ValveState.Opened, TimeSpan.FromSeconds(1));

            Assert.True(tm.RequestTransfer(LL, PM1));
            RunUntil(() => robot.State == RobotState.Moving, TimeSpan.FromMilliseconds(200));

            Assert.False(llGate.Close());
            Assert.Contains("TM.Robot 진입 중", llGate.ClosePermissive.BlockedReasons);
            Assert.Equal(ValveState.Opened, llGate.State);

            RunUntil(() => robot.State == RobotState.Ready, TimeSpan.FromSeconds(1));
            Assert.True(llGate.Close());                                // 암이 빠지면 닫을 수 있다
        }

        [Fact]
        public void RobotNoResponse_RobotFault_ModuleAborts()
        {
            ToIdleAtVacuum();
            Assert.True(llGate.Open());
            robot.RespondsToCommand = false;

            Assert.True(tm.RequestTransfer(LL, PM1));
            RunUntil(() => tm.State == OperationState.Aborted, TimeSpan.FromSeconds(3));

            Assert.NotNull(tm.Fault);
            Assert.Equal("TM.Robot", tm.Fault.Source);
            Assert.Equal(RobotFault.MotionTimeout, tm.Fault.Code);
            Assert.False(tm.TransferRequested);                         // Aborting이 요청 해제
            Assert.Equal(LL, robot.Target);                             // 암 위치를 모르므로 Target 유지
            Assert.False(llGate.Close());                               // 게이트는 닫을 수 없다
            Assert.False(tm.Home());                                    // Fault 중 Home 거부
        }

        [Fact]
        public void Stop_DuringTransfer_FinishesPlace_ThenStopped()
        {
            ToIdleAtVacuum();
            Assert.True(llGate.Open());
            Assert.True(pmGate.Open());

            Assert.True(tm.RequestTransfer(LL, PM1));
            RunUntil(() => robot.HasWafer, TimeSpan.FromSeconds(1));

            Assert.True(tm.Stop());
            RunUntil(() => tm.State == OperationState.Stopped, TimeSpan.FromSeconds(2));

            Assert.False(robot.HasWafer);                               // 웨이퍼를 든 채로 서지 않는다
            Assert.False(tm.TransferRequested);
            Assert.Null(tm.Fault);
        }
        #endregion
    }
}
