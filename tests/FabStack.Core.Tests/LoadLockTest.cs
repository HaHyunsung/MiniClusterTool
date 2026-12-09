using System;
using FabStack.Core;
using FabStack.Cluster;

namespace FabStack.Core.Tests
{
    // 스캔 순서: 장치 7개 → 물리 모델 → 상태머신 → 모듈
    public class LoadLockTest
    {
        #region Fields
        private readonly FakeClock clock;
        private readonly FakeScanCycle scanCycle;
        private readonly SimValve atmGate;
        private readonly SimValve vacGate;
        private readonly SimPump pump;
        private readonly SimValve pumpValve;
        private readonly SimValve ventValve;
        private readonly SimAnalogSensor pressure;
        private readonly SimVacuumModel physics;
        private readonly SimServoAxis elevator;
        private readonly VacuumChamber chamber;
        private readonly ModeSelector mode;
        private readonly LoadLock loadLock;
        #endregion

        #region Constructor
        public LoadLockTest()
        {
            TimeSpan scan = TimeSpan.FromMilliseconds(10);
            TimeSpan working = TimeSpan.FromMilliseconds(100);
            TimeSpan deviceTimeout = TimeSpan.FromSeconds(1);

            clock = new FakeClock();
            scanCycle = new FakeScanCycle(clock, scan);

            atmGate = new SimValve("LL.AtmGate", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            vacGate = new SimValve("LL.VacGate", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            pump = new SimPump("LL.Pump", PumpState.Stopped, working, deviceTimeout, clock, scanCycle);
            pumpValve = new SimValve("LL.PumpValve", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            ventValve = new SimValve("LL.Vent", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            pressure = new SimAnalogSensor("LL.Pressure", 760, -1, 1000, scanCycle);
            physics = new SimVacuumModel(pressure, pump, pumpValve, ventValve,
                                          pumpRate: 400, ventRate: 400, basePressure: 0.01, atmPressure: 760,
                                          scan, scanCycle);

            chamber = new VacuumChamber("LL", pump, pumpValve, ventValve, pressure,
                                        new VacuumSetpoints(VacuumLimit: 0.1, AtmosphereLimit: 750,
                                                            PumpDownTimeout: TimeSpan.FromSeconds(5),
                                                            VentTimeout: TimeSpan.FromSeconds(5)));

            // 원점 0 = 로드 위치, 슬롯 n = 20 + (n-1) x 10 mm. 200 mm/s라 슬롯 한 칸에 50 ms
            elevator = new SimServoAxis("LL.Elevator", initPosition: 35, speed: 200, minPosition: 0, maxPosition: 200,
                                        deviceTimeout, scan, clock, scanCycle);

            mode = new ModeSelector(OperationMode.Auto);
            loadLock = new LoadLock("LL", atmGate, vacGate, chamber, elevator, ElevatorSetpoints.Default, slotCount: 5, mode,
                                    new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(1)), clock, scanCycle);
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
                $"조건 미충족. State={loadLock.State}, Step={loadLock.CurrentStep?.Name}, P={chamber.Pressure:F2}, " +
                $"PumpValve={pumpValve.State}, Vent={ventValve.State}, Pump={pump.State}, Z={elevator.State}/{elevator.Position:F1}, Fault={loadLock.Fault}");
        }

        private void ToHomed()
        {
            Assert.True(loadLock.Abort());
            RunUntil(() => loadLock.State == OperationState.Aborted, TimeSpan.FromSeconds(1));
            Assert.True(loadLock.Home());
            RunUntil(() => loadLock.State == OperationState.Homed, TimeSpan.FromSeconds(2));
        }

        private void ToIdle()
        {
            ToHomed();
            Assert.True(loadLock.Run());
            Assert.Equal(OperationState.Idle, loadLock.State);
        }

        [Fact]
        public void Home_ClosesAllValves_StartsPump_ThenHomed()
        {
            ToHomed();

            Assert.Equal(ValveState.Closed, atmGate.State);
            Assert.Equal(ValveState.Closed, vacGate.State);
            Assert.Equal(ValveState.Closed, pumpValve.State);
            Assert.Equal(ValveState.Closed, ventValve.State);
            Assert.Equal(PumpState.Running, pump.State);
            Assert.True(loadLock.StandStill);
            Assert.True(chamber.IsAtAtmosphere);
            Assert.Equal(AxisState.Ready, elevator.State);              // Z축 원점 복귀까지 끝나야 Homed
            Assert.Equal(0, elevator.Position);
            Assert.True(loadLock.AtLoadPosition);
            Assert.Null(loadLock.SlotAtTransferLevel);                  // 로드 위치는 슬롯 위치가 아니다
        }

        [Fact]
        public void RequestPumpDown_OpensPumpValve_ReachesVacuum_ThenIdle()
        {
            ToIdle();

            Assert.True(loadLock.RequestPumpDown());
            RunUntil(() => loadLock.State == OperationState.Running, TimeSpan.FromMilliseconds(100));
            RunUntil(() => pumpValve.State == ValveState.Opened, TimeSpan.FromSeconds(1));
            RunUntil(() => chamber.IsAtVacuum, TimeSpan.FromSeconds(5));
            RunUntil(() => loadLock.State == OperationState.Idle, TimeSpan.FromMilliseconds(100));

            Assert.False(loadLock.PumpDownRequested);
            Assert.Equal(ValveState.Opened, pumpValve.State);          // 진공 유지
            Assert.Equal(ValveState.Closed, ventValve.State);
            Assert.Null(loadLock.Fault);
        }

        [Fact]
        public void RequestVent_ClosesPumpValve_OpensVent_ReachesAtmosphere_ClosesVent()
        {
            ToIdle();
            Assert.True(loadLock.RequestPumpDown());
            RunUntil(() => chamber.IsAtVacuum && loadLock.State == OperationState.Idle, TimeSpan.FromSeconds(6));

            Assert.True(loadLock.RequestVent());
            RunUntil(() => pumpValve.State == ValveState.Closed, TimeSpan.FromSeconds(1));
            RunUntil(() => ventValve.State == ValveState.Opened, TimeSpan.FromSeconds(1));
            RunUntil(() => chamber.IsAtAtmosphere, TimeSpan.FromSeconds(5));
            RunUntil(() => loadLock.State == OperationState.Idle, TimeSpan.FromMilliseconds(300));

            Assert.False(loadLock.VentRequested);
            Assert.Equal(ValveState.Closed, ventValve.State);
            Assert.True(chamber.IsIsolated);
            Assert.Null(loadLock.Fault);
        }

        [Fact]
        public void VentValveNoResponse_ValveFault_ModuleAborts()
        {
            ToIdle();
            ventValve.RespondsToCommand = false;

            Assert.True(loadLock.RequestVent());
            RunUntil(() => loadLock.State == OperationState.Aborted, TimeSpan.FromSeconds(3));

            Assert.NotNull(loadLock.Fault);
            Assert.Equal("LL.Vent", loadLock.Fault.Source);
            Assert.Equal(ValveFault.OpenTimeout, loadLock.Fault.Code);
            Assert.False(loadLock.VentRequested);                       // Aborting이 요청 해제
            Assert.False(loadLock.Home());                              // Fault 중 Home 거부
        }

        [Fact]
        public void PressureNotReached_StepTimeout_ModuleAborts_AndIsolates()
        {
            ToIdle();
            physics.PumpEffective = false;

            Assert.True(loadLock.RequestPumpDown());
            RunUntil(() => loadLock.State == OperationState.Aborted, TimeSpan.FromSeconds(8));

            Assert.NotNull(loadLock.Fault);
            Assert.Equal("LL", loadLock.Fault.Source);                  // 공정 타임아웃은 모듈 이름으로
            Assert.Equal(SequenceFault.StepTimeout, loadLock.Fault.Code);
            Assert.Contains("진공 도달 대기", loadLock.Fault.Message);
            Assert.Equal(ValveState.Closed, pumpValve.State);           // Aborting이 격리
            Assert.Equal(PumpState.Running, pump.State);                // 펌프는 계속
        }

        [Fact]
        public void Interlock_VentOpenRejected_WhilePumpValveOpened()
        {
            ToIdle();
            Assert.True(loadLock.RequestPumpDown());
            RunUntil(() => pumpValve.State == ValveState.Opened, TimeSpan.FromSeconds(1));

            Assert.False(ventValve.Open());
            Assert.Contains("LL.PumpValve 열림", ventValve.OpenPermissive.BlockedReasons);
            Assert.Equal(ValveState.Closed, ventValve.State);

            Assert.False(atmGate.Open());                               // 격리 안 됨 + 대기압 아님
            Assert.False(loadLock.RequestVent());                       // 펌핑 요청 처리 중엔 벤트 요청 거부
        }

        [Fact]
        public void RequestIndex_MovesElevatorToSlotPosition_ThenIdle()
        {
            ToIdle();

            Assert.False(loadLock.RequestIndex(0));                     // 없는 슬롯
            Assert.False(loadLock.RequestIndex(6));
            Assert.True(loadLock.RequestIndex(3));
            Assert.False(loadLock.RequestIndex(4));                     // 처리 중엔 새 요청 거부
            RunUntil(() => elevator.State == AxisState.Moving, TimeSpan.FromMilliseconds(100));
            Assert.Null(loadLock.SlotAtTransferLevel);                  // 움직이는 동안에는 어느 슬롯도 아니다

            RunUntil(() => !loadLock.Busy && loadLock.State == OperationState.Idle, TimeSpan.FromSeconds(1));
            Assert.Equal(40, elevator.Position);                        // 20 + 2 x 10
            Assert.Equal(3, loadLock.SlotAtTransferLevel);

            // 이미 그 슬롯이면 움직이지 않고 끝난다
            Assert.True(loadLock.RequestIndex(3));
            RunUntil(() => !loadLock.Busy, TimeSpan.FromMilliseconds(100));
            Assert.Equal(3, loadLock.SlotAtTransferLevel);
            Assert.Null(loadLock.Fault);
        }

        [Fact]
        public void RequestOpenAtmGate_LowersElevatorToLoadPosition_BeforeOpeningDoor()
        {
            ToIdle();
            Assert.True(loadLock.RequestIndex(5));
            RunUntil(() => loadLock.SlotAtTransferLevel == 5, TimeSpan.FromSeconds(1));
            RunUntil(() => !loadLock.Busy, TimeSpan.FromMilliseconds(100));

            Assert.False(atmGate.Open());                               // 슬롯 위치에서는 문을 열 수 없다
            Assert.Contains("LL.Elevator 로드 위치 아님", atmGate.OpenPermissive.BlockedReasons);

            Assert.True(loadLock.RequestOpenAtmGate());
            RunUntil(() => atmGate.State == ValveState.Opened && !loadLock.Busy, TimeSpan.FromSeconds(5));
            Assert.True(loadLock.AtLoadPosition);

            // 문이 열려 있는 동안에는 Z축이 움직이지 않는다
            Assert.False(elevator.MoveTo(20));
            Assert.Contains("LL.AtmGate 열림", elevator.MovePermissive.BlockedReasons);
            Assert.Null(loadLock.Fault);
        }

        [Fact]
        public void ElevatorNoResponse_AxisFault_ModuleAborts_AndNeedsHomingAgain()
        {
            ToIdle();
            elevator.RespondsToCommand = false;

            Assert.True(loadLock.RequestIndex(2));
            RunUntil(() => loadLock.State == OperationState.Aborted, TimeSpan.FromSeconds(3));

            Assert.NotNull(loadLock.Fault);
            Assert.Equal("LL.Elevator", loadLock.Fault.Source);
            Assert.Equal(AxisFault.MoveTimeout, loadLock.Fault.Code);
            Assert.False(loadLock.Busy);                                // Aborting이 요청 해제
            Assert.Null(loadLock.SlotAtTransferLevel);

            // 조치 후: Fault 해제만으로는 위치를 믿지 않는다. Home에서 원점 복귀를 다시 한다
            elevator.RespondsToCommand = true;
            loadLock.ClearFault();
            Assert.Equal(AxisState.Unknown, elevator.State);
            Assert.True(loadLock.Home());
            RunUntil(() => loadLock.State == OperationState.Homed, TimeSpan.FromSeconds(2));
            Assert.Equal(AxisState.Ready, elevator.State);
            Assert.Equal(0, elevator.Position);
        }

        [Fact]
        public void Abort_StopsElevatorWhereItIs()
        {
            ToIdle();
            Assert.True(loadLock.RequestIndex(5));
            RunUntil(() => elevator.State == AxisState.Moving && elevator.Position > 10, TimeSpan.FromSeconds(1));

            Assert.True(loadLock.Abort());
            RunUntil(() => loadLock.State == OperationState.Aborted, TimeSpan.FromSeconds(1));

            Assert.True(elevator.StandStill);
            Assert.InRange(elevator.Position, 10, 59);                  // 슬롯 5(60 mm)에 닿기 전에 섰다
            Assert.Null(loadLock.Fault);
        }
        #endregion
    }
}
