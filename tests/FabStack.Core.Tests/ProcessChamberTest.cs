using System;
using System.Linq;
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
        private readonly SimValve gate;
        private readonly SimPump pump;
        private readonly SimValve pumpValve;
        private readonly SimValve ventValve;
        private readonly SimAnalogSensor pressure;
        private readonly SimHeater heater;
        private readonly SimValve[] gases;
        private readonly SimVacuumModel physics;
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

            gate = new SimValve("PM1.Gate", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            pump = new SimPump("PM1.Pump", PumpState.Stopped, working, deviceTimeout, clock, scanCycle);
            pumpValve = new SimValve("PM1.PumpValve", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            ventValve = new SimValve("PM1.Vent", ValveState.Closed, working, deviceTimeout, clock, scanCycle);
            pressure = new SimAnalogSensor("PM1.Pressure", 760, -1, 1000, scanCycle);
            heater = new SimHeater("PM1.Heater", initTemperature: 25, rampRate: 500, tolerance: 1, scan, scanCycle);
            gases = new[]
            {
                new SimValve("PM1.Gas1", ValveState.Closed, working, deviceTimeout, clock, scanCycle),
                new SimValve("PM1.Gas2", ValveState.Closed, working, deviceTimeout, clock, scanCycle),
                new SimValve("PM1.Gas3", ValveState.Closed, working, deviceTimeout, clock, scanCycle)
            };
            physics = new SimVacuumModel(pressure, pump, pumpValve, ventValve,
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
            recipe = new ProcessRecipe("Test", Temperature: 200,
                                       Steps: new[] { new ProcessStep(new[] { true, false, true }, TimeSpan.FromMilliseconds(500)) },
                                       RampTimeout: TimeSpan.FromSeconds(2));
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
            Assert.Equal("스텝 1/1 유지 0.5초", pm.CurrentStep?.Name);
            Assert.Equal(ValveState.Opened, gases[0].State);

            RunUntil(() => pm.State == OperationState.Idle, TimeSpan.FromSeconds(2));

            Assert.True(AllGasClosed());
            Assert.Equal(1, pm.ProcessCount);
            Assert.False(pm.ProcessRequested);
            Assert.Equal(HeaterState.AtTarget, heater.State);           // 히터는 켠 채로 유지
            Assert.Null(pm.Fault);
        }

        // 여러 스텝: 스텝마다 가스 밸브 조합이 바뀌고, 스텝별 시간만큼 유지한 뒤 다음 스텝으로 넘어간다
        [Fact]
        public void Process_MultipleSteps_SwitchesGasesPerStep_InOrder()
        {
            ToIdleAtVacuum();
            ProcessRecipe multi = recipe with
            {
                Steps = new[]
                {
                    new ProcessStep(new[] { true, false, false }, TimeSpan.FromMilliseconds(300)),
                    new ProcessStep(new[] { false, false, true }, TimeSpan.FromMilliseconds(300)),
                    new ProcessStep(new[] { false, true, true }, TimeSpan.FromMilliseconds(300))
                }
            };
            ValveState[] Gas() => gases.Select(gas => gas.State).ToArray();

            Assert.True(pm.RequestProcess(multi));

            RunUntil(() => pm.CurrentStep?.Name == "스텝 1/3 유지 0.3초", TimeSpan.FromSeconds(3));
            Assert.Equal(new[] { ValveState.Opened, ValveState.Closed, ValveState.Closed }, Gas());

            RunUntil(() => pm.CurrentStep?.Name == "스텝 2/3 유지 0.3초", TimeSpan.FromSeconds(2));
            Assert.Equal(new[] { ValveState.Closed, ValveState.Closed, ValveState.Opened }, Gas());

            RunUntil(() => pm.CurrentStep?.Name == "스텝 3/3 유지 0.3초", TimeSpan.FromSeconds(2));
            Assert.Equal(new[] { ValveState.Closed, ValveState.Opened, ValveState.Opened }, Gas());     // 가스 3은 열린 채로 이어진다

            RunUntil(() => pm.State == OperationState.Idle, TimeSpan.FromSeconds(2));
            Assert.True(AllGasClosed());
            Assert.Equal(1, pm.ProcessCount);
            Assert.Null(pm.Fault);
        }

        // 진행 상황: 단계와 스텝 번호, 스텝 유지 시간, 공정 시작부터의 시간을 내놓는다. 끝나면 걸린 시간에서 멈춘다
        [Fact]
        public void Progress_ReportsPhaseStepAndElapsedTimes_AndFreezesWhenDone()
        {
            ToIdleAtVacuum();
            Assert.Null(pm.Progress);                                   // 공정한 적이 없다
            ProcessRecipe two = recipe with
            {
                Steps = new[]
                {
                    new ProcessStep(new[] { true, false, false }, TimeSpan.FromMilliseconds(300)),
                    new ProcessStep(new[] { false, false, true }, TimeSpan.FromMilliseconds(400))
                }
            };
            pm.Wafer = new Wafer(7, two);

            Assert.True(pm.RequestProcess(two));
            RunUntil(() => pm.Progress?.Phase == ProcessPhase.Ramping, TimeSpan.FromSeconds(1));
            ProcessProgress ramping = pm.Progress!;
            Assert.Same(two, ramping.Recipe);
            Assert.Equal((7, 0, TimeSpan.Zero), (ramping.WaferId, ramping.StepNumber, ramping.StepElapsed));

            RunUntil(() => pm.Progress!.Phase == ProcessPhase.GasSwitching, TimeSpan.FromSeconds(3));
            Assert.Equal(1, pm.Progress!.StepNumber);                   // 가스 밸브를 맞추는 동안에는 유지 시간이 흐르지 않는다
            Assert.Equal(TimeSpan.Zero, pm.Progress.StepElapsed);

            RunUntil(() => pm.Progress!.Phase == ProcessPhase.Holding, TimeSpan.FromSeconds(1));
            scanCycle.RunScans(TimeSpan.FromMilliseconds(100));
            ProcessProgress holding = pm.Progress!;
            Assert.Equal((1, ProcessPhase.Holding), (holding.StepNumber, holding.Phase));
            Assert.InRange(holding.StepElapsed, TimeSpan.FromMilliseconds(90), TimeSpan.FromMilliseconds(120));
            Assert.True(holding.Elapsed > holding.StepElapsed);         // 공정 시간에는 승온과 밸브 동작도 들어간다

            RunUntil(() => pm.Progress!.StepNumber == 2 && pm.Progress.Phase == ProcessPhase.Holding, TimeSpan.FromSeconds(2));
            Assert.True(pm.Progress!.StepElapsed < TimeSpan.FromMilliseconds(50));      // 스텝이 바뀌면 유지 시간은 0부터 다시 센다

            RunUntil(() => pm.Progress!.Phase == ProcessPhase.Done, TimeSpan.FromSeconds(3));
            ProcessProgress done = pm.Progress!;
            Assert.Equal((2, TimeSpan.Zero), (done.StepNumber, done.StepElapsed));
            Assert.True(done.Elapsed >= TimeSpan.FromMilliseconds(700));
            scanCycle.RunScans(TimeSpan.FromSeconds(1));
            Assert.Equal(done.Elapsed, pm.Progress!.Elapsed);           // 끝난 뒤에는 더 흐르지 않는다
            Assert.Equal(1, pm.ProcessCount);

            // Abort하면 진행 표시도 지운다
            Assert.True(pm.Abort());
            RunUntil(() => pm.State == OperationState.Aborted, TimeSpan.FromSeconds(3));
            Assert.Null(pm.Progress);
        }

        // 스텝이 없거나 가스 수가 챔버와 다른 레시피는 받지 않는다
        [Fact]
        public void RequestProcess_RejectsRecipeThatDoesNotFitChamber()
        {
            ToIdleAtVacuum();

            Assert.False(pm.RequestProcess(recipe with { Steps = Array.Empty<ProcessStep>() }));
            Assert.False(pm.RequestProcess(recipe with { Steps = new[] { new ProcessStep(new[] { true, false }, TimeSpan.FromSeconds(1)) } }));
            Assert.False(pm.ProcessRequested);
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
