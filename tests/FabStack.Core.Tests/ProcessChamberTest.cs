using System;
using FabStack.Core;
using FabStack.Cluster;

namespace FabStack.Core.Tests
{
    // 스캔 순서: 장치(게이트, 챔버 장치 4, 히터, 가스 밸브 3) → 물리 모델 → 상태머신 → 모듈
    public class ProcessChamberTest
    {
        #region Fields
        private readonly FakeClock clock;
        private readonly FakeScanCycle scanCycle;
        private readonly FakeValve gate;
        private readonly FakePump pump;
        private readonly FakeValve pumpValve;
        private readonly FakeValve ventValve;
        private readonly FakeAnalogSensor pressure;
        private readonly FakeHeater heater;
        private readonly FakeValve[] gases;
        private readonly FakeVacuumModel physics;
        private readonly VacuumChamber chamber;
        private readonly ModeSelector mode;
        private readonly ProcessChamber pm;
        private readonly ProcessRecipe recipe;
        #endregion

        #region Constructor
        public ProcessChamberTest()
        {
            TimeSpan scan = TimeSpan.FromMilliseconds(10);
            TimeSpan working = TimeSpan.FromMilliseconds(100);
            TimeSpan deviceTimeout = TimeSpan.FromSeconds(1);

            clock = new FakeClock();
            scanCycle = new FakeScanCycle(clock, scan);

            gate = new FakeValve("PM1.Gate", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            pump = new FakePump("PM1.Pump", PumpState.Stopped, working, deviceTimeout, clock, scanCycle);
            pumpValve = new FakeValve("PM1.PumpValve", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            ventValve = new FakeValve("PM1.Vent", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            pressure = new FakeAnalogSensor("PM1.Pressure", 760, -1, 1000, scanCycle);
            heater = new FakeHeater("PM1.Heater", initTemperature: 25, rampRate: 500, tolerance: 1, scan, scanCycle);
            gases = new[]
            {
                new FakeValve("PM1.Gas1", ValveState.Closed, working, deviceTimeout, clock, scanCycle),
                new FakeValve("PM1.Gas2", ValveState.Closed, working, deviceTimeout, clock, scanCycle),
                new FakeValve("PM1.Gas3", ValveState.Closed, working, deviceTimeout, clock, scanCycle)
            };
            physics = new FakeVacuumModel(pressure, pump, pumpValve, ventValve,
                                          pumpRate: 400, ventRate: 400, basePressure: 0.01, atmPressure: 760,
                                          scan, scanCycle);

            chamber = new VacuumChamber("PM1", pump, pumpValve, ventValve, pressure,
                                        new VacuumSetpoints(VacuumLimit: 0.1, AtmosphereLimit: 750,
                                                            PumpDownTimeout: TimeSpan.FromSeconds(5),
                                                            VentTimeout: TimeSpan.FromSeconds(5)));

            mode = new ModeSelector(OperationMode.Auto);
            pm = new ProcessChamber("PM1", gate, chamber, heater, gases, mode,
                                    new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(1)), clock, scanCycle);

            // 가스 1·3 열기, 200도, 0.5초 유지
            recipe = new ProcessRecipe("Test", Temperature: 200, GasOpen: new[] { true, false, true },
                                       HoldTime: TimeSpan.FromMilliseconds(500), RampTimeout: TimeSpan.FromSeconds(2));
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
                $"조건 미충족. State={pm.State}, Step={pm.CurrentStep?.Name}, P={chamber.Pressure:F2}, T={heater.Temperature:F1}, " +
                $"Heater={heater.State}, Gate={gate.State}, Gas={gases[0].State}/{gases[1].State}/{gases[2].State}, Fault={pm.Fault}");
        }

        private bool AllGasClosed() => gases.All(g => g.State == ValveState.Closed);

        private void ToHomed()
        {
            Assert.True(pm.Abort());
            RunUntil(() => pm.State == OperationState.Aborted, TimeSpan.FromSeconds(1));
            Assert.True(pm.Home());
            RunUntil(() => pm.State == OperationState.Homed, TimeSpan.FromSeconds(2));
        }

        // Run → 펌핑 완료 → 요청 대기(Idle)까지
        private void ToIdleAtVacuum()
        {
            ToHomed();
            Assert.True(pm.Run());
            RunUntil(() => chamber.IsAtVacuum && pm.State == OperationState.Idle, TimeSpan.FromSeconds(6));
        }

        [Fact]
        public void Home_ClosesGateAndGases_HeaterOff_StartsPump()
        {
            ToHomed();

            Assert.Equal(ValveState.Closed, gate.State);
            Assert.True(AllGasClosed());
            Assert.Equal(HeaterState.Off, heater.State);
            Assert.Equal(PumpState.Running, pump.State);
            Assert.True(chamber.IsIsolated);
            Assert.True(chamber.IsAtAtmosphere);                        // 펌핑은 Auto에서
            Assert.True(pm.StandStill);
        }

        [Fact]
        public void Run_PumpsDownToVacuum_ThenIdle()
        {
            ToHomed();

            Assert.True(pm.Run());
            RunUntil(() => pm.State == OperationState.Running, TimeSpan.FromMilliseconds(100));
            RunUntil(() => chamber.IsAtVacuum, TimeSpan.FromSeconds(5));
            RunUntil(() => pm.State == OperationState.Idle, TimeSpan.FromMilliseconds(100));

            Assert.Equal(ValveState.Opened, pumpValve.State);           // 진공 유지
            Assert.Null(pm.Fault);
        }

        [Fact]
        public void Process_Heats_OpensRecipeGases_Holds_ClosesGases_ThenIdle()
        {
            ToIdleAtVacuum();

            Assert.True(pm.RequestProcess(recipe));
            Assert.False(pm.RequestProcess(recipe));                    // 처리 중엔 새 요청 거부
            RunUntil(() => heater.State == HeaterState.AtTarget, TimeSpan.FromSeconds(2));
            RunUntil(() => gases[0].State == ValveState.Opened && gases[2].State == ValveState.Opened, TimeSpan.FromSeconds(1));
            Assert.Equal(ValveState.Closed, gases[1].State);            // 레시피에 없는 가스는 닫힌 채

            scanCycle.RunScans(TimeSpan.FromMilliseconds(300));         // 유지 시간(0.5초) 안에는 계속 공정 중
            Assert.Equal("공정 유지", pm.CurrentStep?.Name);
            Assert.Equal(ValveState.Opened, gases[0].State);

            RunUntil(() => pm.State == OperationState.Idle, TimeSpan.FromSeconds(2));

            Assert.True(AllGasClosed());
            Assert.Equal(1, pm.ProcessCount);
            Assert.False(pm.ProcessRequested);
            Assert.Equal(HeaterState.AtTarget, heater.State);           // 히터는 켠 채로 유지
            Assert.Null(pm.Fault);
        }

        [Fact]
        public void Interlock_GasAndGate_ExcludeEachOther()
        {
            ToIdleAtVacuum();

            // 게이트가 열려 있으면 가스를 열 수 없다
            Assert.True(gate.Open());
            RunUntil(() => gate.State == ValveState.Opened, TimeSpan.FromSeconds(1));
            Assert.False(gases[0].Open());
            Assert.Contains("PM1.Gate 열림", gases[0].OpenPermissive.BlockedReasons);
            Assert.True(gate.Close());
            RunUntil(() => gate.State == ValveState.Closed, TimeSpan.FromSeconds(1));

            // 가스가 열려 있으면 게이트를 열 수 없다
            Assert.True(pm.RequestProcess(recipe));
            RunUntil(() => gases[0].State == ValveState.Opened, TimeSpan.FromSeconds(3));
            Assert.False(gate.Open());
            Assert.Contains("가스 밸브 열림", gate.OpenPermissive.BlockedReasons);
            Assert.Equal(ValveState.Closed, gate.State);
        }

        [Fact]
        public void GasValveNoResponse_ValveFault_ModuleAborts_HeaterOff()
        {
            ToIdleAtVacuum();
            gases[0].RespondsToCommand = false;

            Assert.True(pm.RequestProcess(recipe));
            RunUntil(() => pm.State == OperationState.Aborted, TimeSpan.FromSeconds(5));

            Assert.NotNull(pm.Fault);
            Assert.Equal("PM1.Gas1", pm.Fault.Source);
            Assert.Equal(ValveFault.OpenTimeout, pm.Fault.Code);
            Assert.Equal(HeaterState.Off, heater.State);                // Aborting이 히터를 끈다
            Assert.Equal(ValveState.Closed, gases[2].State);
            Assert.False(pm.ProcessRequested);                          // Aborting이 요청 해제
            Assert.Equal(0, pm.ProcessCount);
            Assert.False(pm.Home());                                    // Fault 중 Home 거부
        }

        [Fact]
        public void TemperatureNotReached_StepTimeout_ModuleAborts()
        {
            ToIdleAtVacuum();
            heater.HeatEffective = false;

            Assert.True(pm.RequestProcess(recipe));
            RunUntil(() => pm.State == OperationState.Aborted, TimeSpan.FromSeconds(5));

            Assert.NotNull(pm.Fault);
            Assert.Equal("PM1", pm.Fault.Source);                       // 공정 타임아웃은 모듈 이름으로
            Assert.Equal(SequenceFault.StepTimeout, pm.Fault.Code);
            Assert.Contains("승온", pm.Fault.Message);
            Assert.Equal(HeaterState.Off, heater.State);
            Assert.True(AllGasClosed());
            Assert.Equal(0, pm.ProcessCount);
        }

        [Fact]
        public void Stop_DuringProcess_FinishesProcess_ThenStopped()
        {
            ToIdleAtVacuum();

            Assert.True(pm.RequestProcess(recipe));
            RunUntil(() => gases[0].State == ValveState.Opened, TimeSpan.FromSeconds(3));

            Assert.True(pm.Stop());
            RunUntil(() => pm.State == OperationState.Stopped, TimeSpan.FromSeconds(3));

            Assert.Equal(1, pm.ProcessCount);                           // 하던 공정은 끝낸다
            Assert.True(AllGasClosed());
            Assert.False(pm.ProcessRequested);
            Assert.Null(pm.Fault);
        }
        #endregion
    }
}
