using System;
using System.Linq;
using FabStack.Core;
using FabStack.Cluster;
using FabStack.Cluster.Infrastructure;

namespace FabStack.Core.Tests
{
    // 가상 장비 쪽(모의 장치 + SimDeviceHost)과 제어기 쪽(RemoteEquipment + 원격 장치 + 모듈 + 장비)을
    // 메모리 통로로 이어 통신 경로 전체를 검증한다. 소켓만 빠져 있고 메시지는 실제와 같이 직렬화된다.
    // 스캔 순서: 모의 장치 → SimDeviceHost → RemoteEquipment → 원격 장치 → 모듈 → 장비
    public class RemoteClusterTest
    {
        #region Fields
        private static readonly TimeSpan Scan = TimeSpan.FromMilliseconds(10);

        private readonly FakeClock clock = new();
        private readonly FakeScanCycle scanCycle;
        private readonly LoopbackLink.Wire wire;
        private readonly SimCluster sim;
        private readonly RemoteEquipment equipment;
        private readonly ClusterDevices devices;
        private readonly ClusterTool tool;
        #endregion

        #region Constructor
        public RemoteClusterTest()
        {
            scanCycle = new FakeScanCycle(clock, Scan);
            (LoopbackLink controllerEnd, LoopbackLink equipmentEnd, LoopbackLink.Wire wire) = LoopbackLink.CreatePair();
            this.wire = wire;

            sim = new SimCluster(SimTimings.Demo, chamberCount: 2, clock, scanCycle);
            _ = new SimDeviceHost(sim, equipmentEnd, reportPeriod: TimeSpan.FromMilliseconds(50), clock, scanCycle);

            equipment = new RemoteEquipment(controllerEnd, linkTimeout: TimeSpan.FromSeconds(1), clock, scanCycle);
            devices = RemoteCluster.Create(equipment, chamberCount: 2, deviceTimeout: TimeSpan.FromSeconds(5), clock, scanCycle);

            ClusterSettings settings = new ClusterSettings(
                Setpoints: new VacuumSetpoints(VacuumLimit: 0.1, AtmosphereLimit: 750,
                                               PumpDownTimeout: TimeSpan.FromSeconds(10), VentTimeout: TimeSpan.FromSeconds(10)),
                ModuleTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(5)),
                ToolTimeouts: new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(10)),
                SlotCount: 3);
            tool = ClusterBuilder.Build(devices, settings, new ModeSelector(OperationMode.Auto), clock, scanCycle);
        }
        #endregion

        #region Methods
        private void RunUntil(Func<bool> condition, TimeSpan max)
        {
            TimeSpan elapsed = TimeSpan.Zero;
            while (!condition() && elapsed < max)
            {
                scanCycle.RunScans(Scan);
                elapsed += Scan;
            }
            Assert.True(condition(),
                $"조건 미충족. Connected={equipment.Connected}, Tool={tool.State}/{tool.CurrentStep?.Name}, " +
                $"LL={tool.LoadLock.State}/{tool.LoadLock.CurrentStep?.Name}, TM={tool.TransferModule.State}/{tool.TransferModule.CurrentStep?.Name}, " +
                $"Fault={tool.Fault}");
        }

        // 첫 상태 보고를 받는다. 기동 직후 접속을 기다리는 동안은 통신 단절로 보지 않으므로 Fault가 없어야 한다
        private void Connect()
        {
            RunUntil(() => equipment.Connected, TimeSpan.FromSeconds(1));
            scanCycle.RunScans(TimeSpan.FromMilliseconds(100));
            Assert.Null(tool.Fault);
        }

        private void StartTool()
        {
            Connect();
            Assert.True(tool.Abort());
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(10));
            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(30));
            Assert.True(tool.Run());
        }

        // 기동 → LL 문이 열리면 3매짜리 랏 투입·시작
        private void StartLot()
        {
            StartTool();
            RunUntil(() => tool.LoadPermissive.IsAllowed, TimeSpan.FromSeconds(60));
            Assert.True(tool.LoadLot("LOT-T"));
            Assert.True(tool.StartLot(TestLots.Job(3, TestLots.Process(holdSeconds: 1))));
        }

        [Fact]
        public void NotConnected_DevicesAreLinkDown_AndRejectCommands()
        {
            wire.Connected = false;                                     // 한 번도 접속하지 못한 상태
            IValve vent = devices.LoadLock.Vacuum.VentValve;

            // 기동 후 접속 대기 시간(linkTimeout 1초) 안에는 통신 단절이 아니다. 명령만 받지 않는다
            scanCycle.RunScans(TimeSpan.FromMilliseconds(900));
            Assert.Null(vent.Fault);
            Assert.False(equipment.LinkDown);
            Assert.False(vent.Open());

            // 대기 시간이 지나도록 붙지 못하면 통신 단절
            scanCycle.RunScans(TimeSpan.FromMilliseconds(200));
            Assert.True(equipment.LinkDown);
            Assert.NotNull(vent.Fault);
            Assert.Equal(RemoteFault.LinkDown, vent.Fault.Code);
            Assert.Equal(ValveState.Unknown, vent.State);
            Assert.False(vent.Open());
            Assert.True(double.IsNaN(devices.LoadLock.Vacuum.Pressure.Value));
        }

        [Fact]
        public void RemoteValve_Open_ShowsOpeningAtOnce_ThenOpenedFromReport()
        {
            Connect();
            IValve vent = devices.LoadLock.Vacuum.VentValve;
            Assert.Equal(ValveState.Closed, vent.State);

            Assert.True(vent.Open());
            Assert.Equal(ValveState.Opening, vent.State);               // 응답 전에도 바로 동작 중으로 보인다
            Assert.False(vent.StandStill);

            RunUntil(() => vent.State == ValveState.Opened, TimeSpan.FromSeconds(2));
            Assert.Equal(ValveState.Opened, sim.Valves["LL.Vent"].State);
            Assert.Null(vent.Fault);
        }

        [Fact]
        public void RemoteAxis_HomeThenMove_ShowsMovingAtOnce_PositionFollowsReport()
        {
            Connect();
            IServoAxis axis = devices.LoadLock.Elevator;
            Assert.Equal(AxisState.Unknown, axis.State);
            Assert.False(axis.MoveTo(30));                              // 원점 복귀 전에는 이동 거부

            Assert.True(axis.Home());
            Assert.Equal(AxisState.Homing, axis.State);                 // 응답 전에도 바로 동작 중으로 보인다
            RunUntil(() => axis.State == AxisState.Ready, TimeSpan.FromSeconds(2));

            Assert.True(axis.MoveTo(30));
            Assert.Equal(AxisState.Moving, axis.State);
            Assert.Equal(30, axis.Target);
            RunUntil(() => axis.State == AxisState.Ready, TimeSpan.FromSeconds(3));
            Assert.Equal(30, axis.Position);
            Assert.Equal(30, sim.Elevator.Position);
            Assert.Null(axis.Fault);
        }

        [Fact]
        public void RemoteAxis_TargetOutOfRange_RejectedByEquipment_BecomesFault()
        {
            Connect();
            IServoAxis axis = devices.LoadLock.Elevator;
            Assert.True(axis.Home());
            RunUntil(() => axis.State == AxisState.Ready, TimeSpan.FromSeconds(2));

            Assert.True(axis.MoveTo(9999));                             // 보내기는 한다. 범위는 축이 안다
            RunUntil(() => axis.Fault is not null, TimeSpan.FromSeconds(1));
            Assert.Equal(RemoteFault.CommandRejected, axis.Fault!.Code);
            Assert.Equal(0, sim.Elevator.Position);
        }

        [Fact]
        public void ThreeWafers_AllProcessed_ThroughLink()
        {
            StartLot();

            RunUntil(() => tool.LotState == LotState.Completed && tool.State == OperationState.Idle, TimeSpan.FromSeconds(300));

            Assert.Equal(3, tool.Cassette!.Wafers.Count(w => w.State == WaferState.Processed));
            Assert.Equal(AxisState.Ready, sim.Elevator.State);          // Z축 명령이 통신을 거쳐 장비 쪽 축까지 간다
            Assert.Equal(0, sim.Elevator.Position);                     // 랏이 끝나면 로드 위치(문이 열려 있다)
            Assert.Null(tool.Fault);
        }

        [Fact]
        public void SimValveNoResponse_ReportedFaultReachesController_ToolAborts()
        {
            StartLot();
            RunUntil(() => tool.ProcessChambers[0].ProcessRequested, TimeSpan.FromSeconds(60));
            sim.Valves["PM2.Gate"].RespondsToCommand = false;           // 둘째 웨이퍼를 받을 PM2의 게이트가 응답하지 않는다

            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(60));

            Assert.NotNull(tool.Fault);
            Assert.Equal("PM2.Gate", tool.Fault.Source);
            Assert.Equal(RemoteFault.DeviceReported, tool.Fault.Code);
            Assert.Contains("OpenTimeout", tool.Fault.Message);
        }

        [Fact]
        public void LinkLost_AllModulesAbort_AfterReconnectAndClear_HomeWorks()
        {
            StartLot();
            RunUntil(() => tool.ProcessChambers[0].ProcessRequested, TimeSpan.FromSeconds(60));

            wire.Connected = false;
            RunUntil(() => tool.State == OperationState.Aborted, TimeSpan.FromSeconds(30));

            Assert.False(equipment.Connected);
            Assert.NotNull(tool.Fault);
            Assert.Equal(RemoteFault.LinkDown, tool.Fault.Code);
            Assert.Equal(OperationState.Aborted, tool.LoadLock.State);
            Assert.Equal(OperationState.Aborted, tool.TransferModule.State);
            Assert.All(tool.ProcessChambers, pm => Assert.Equal(OperationState.Aborted, pm.State));
            Assert.False(tool.Home());                                  // 끊긴 동안에는 기동할 수 없다

            // 다시 붙어도 Fault는 남아 있다. 운전자가 해제해야 한다
            wire.Connected = true;
            RunUntil(() => equipment.Connected, TimeSpan.FromSeconds(1));
            Assert.NotNull(tool.Fault);
            tool.ClearFault();
            scanCycle.RunScans(TimeSpan.FromMilliseconds(100));
            Assert.Null(tool.Fault);

            Assert.True(tool.Home());
            RunUntil(() => tool.State == OperationState.Homed, TimeSpan.FromSeconds(30));
            Assert.Null(tool.Fault);
        }
        #endregion
    }
}
