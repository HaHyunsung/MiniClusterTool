using System;
using System.Collections.Generic;
using System.Linq;
using FabStack.Core;

namespace FabStack.Core.Tests
{
    public class AlarmManagerTest
    {
        #region Fields
        private static readonly TimeSpan Scan = TimeSpan.FromMilliseconds(10);

        private readonly FakeClock clock = new();
        private readonly FakeScanCycle scanCycle;
        private readonly FakeAbortable valve = new("PM1.Gas1");
        private readonly FakeAbortable heater = new("PM1.Heater");
        private readonly DeviceHolder module;
        private readonly CapturingLog log = new();
        private readonly AlarmManager alarms;
        #endregion

        #region Constructor
        // 스캔 순서: 모듈 → 알람 관리자
        public AlarmManagerTest()
        {
            scanCycle = new FakeScanCycle(clock, Scan);
            module = new DeviceHolder("PM1", new[] { valve, heater }, new ModeSelector(OperationMode.Auto),
                                      new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(1)), clock, scanCycle);
            alarms = new AlarmManager(new IFaultSource[] { module },
                                      fault => fault.Code is TestFault.Overheat ? AlarmSeverity.Fatal : AlarmSeverity.Alarm,
                                      log, clock, scanCycle);
        }
        #endregion

        #region Methods
        [Fact]
        public void DeviceFault_RaisesOneAlarm_EvenThoughModuleLatchesSameFault()
        {
            valve.Fault = new Fault("PM1.Gas1", TestFault.NoResponse, "응답 없음");
            scanCycle.RunScans(Scan * 3);

            Assert.Equal(valve.Fault, module.Fault);                    // 모듈이 같은 Fault를 물려받음
            Alarm alarm = Assert.Single(alarms.Active);
            Assert.Equal("TestFault.NoResponse", alarm.Code);
            Assert.Equal("PM1.Gas1", alarm.Source);
            Assert.Equal(AlarmSeverity.Alarm, alarm.Severity);
            Assert.True(alarm.IsActive);
            Assert.Single(log.Raised);
        }

        [Fact]
        public void ClearFault_ClearsAlarm_WithSameId_AndMovesToRecent()
        {
            valve.Fault = new Fault("PM1.Gas1", TestFault.NoResponse, "응답 없음");
            scanCycle.RunScans(Scan);
            DateTimeOffset raisedAt = clock.Now;

            scanCycle.RunScans(TimeSpan.FromSeconds(1));
            module.ClearFault();                                        // 모듈과 하위 장치 Fault 해제
            scanCycle.RunScans(Scan);

            Assert.Empty(alarms.Active);
            Alarm raised = Assert.Single(log.Raised);
            Alarm cleared = Assert.Single(log.Cleared);
            Assert.Equal(raised.Id, cleared.Id);                        // 발생과 해제가 쌍
            Assert.Equal(raisedAt, cleared.RaisedAt);
            Assert.Equal(clock.Now, cleared.ClearedAt);
            Assert.False(cleared.IsActive);
            Assert.Equal(cleared, Assert.Single(alarms.Recent));
        }

        [Fact]
        public void DifferentFaults_SeparateAlarms_SeverityFromMapping()
        {
            valve.Fault = new Fault("PM1.Gas1", TestFault.NoResponse, "응답 없음");
            heater.Fault = new Fault("PM1.Heater", TestFault.Overheat, "과열");
            scanCycle.RunScans(Scan * 2);

            Assert.Equal(2, alarms.Active.Count);
            Assert.Equal(AlarmSeverity.Fatal, alarms.Active.Single(a => a.Source == "PM1.Heater").Severity);
            Assert.Equal(AlarmSeverity.Alarm, alarms.Active.Single(a => a.Source == "PM1.Gas1").Severity);

            heater.Fault = null;                                        // 하나만 해제 (모듈은 첫 원인인 밸브 Fault를 들고 있음)
            scanCycle.RunScans(Scan);

            Assert.Equal("PM1.Gas1", Assert.Single(alarms.Active).Source);
            Assert.Equal("PM1.Heater", Assert.Single(log.Cleared).Source);
        }

        // 원인이 하나인 Fault(통신 단절처럼 장치마다 생기는 것)는 알람 한 건으로 모은다
        [Fact]
        public void AlarmOf_GroupsFaultsWithOneCause_IntoSingleAlarm()
        {
            FakeScanCycle cycle = new FakeScanCycle(clock, Scan);
            DeviceHolder holder = new DeviceHolder("PM1", new[] { valve, heater }, new ModeSelector(OperationMode.Auto),
                                                   new TransitionTimeouts(Aborting: TimeSpan.FromSeconds(1)), clock, cycle);
            CapturingLog grouped = new CapturingLog();
            AlarmManager manager = new AlarmManager(
                new IFaultSource[] { holder }, _ => AlarmSeverity.Fatal, grouped, clock, cycle,
                alarmOf: fault => fault.Code is TestFault.LinkDown ? new Fault("TCP", TestFault.LinkDown, "통신 단절") : fault);

            valve.Fault = new Fault("PM1.Gas1", TestFault.LinkDown, "PM1.Gas1 통신 단절");
            heater.Fault = new Fault("PM1.Heater", TestFault.LinkDown, "PM1.Heater 통신 단절");
            cycle.RunScans(Scan * 2);

            Alarm alarm = Assert.Single(manager.Active);
            Assert.Equal("TCP", alarm.Source);
            Assert.Equal("TestFault.LinkDown", alarm.Code);
            Assert.Single(grouped.Raised);
            Assert.NotNull(heater.Fault);                               // 장치의 Fault는 그대로다

            valve.Fault = null;                                         // 하나라도 남아 있으면 알람은 유지
            holder.ClearFault();
            heater.Fault = new Fault("PM1.Heater", TestFault.LinkDown, "PM1.Heater 통신 단절");
            cycle.RunScans(Scan);
            Assert.Single(manager.Active);
            Assert.Empty(grouped.Cleared);

            holder.ClearFault();                                        // 전부 사라지면 해제
            cycle.RunScans(Scan);
            Assert.Empty(manager.Active);
            Assert.Equal(alarm.Id, Assert.Single(grouped.Cleared).Id);
        }
        #endregion

        #region Test types
        private enum TestFault
        {
            NoResponse,
            Overheat,
            LinkDown
        }

        // 하위 장치만 들고 있는 모듈
        private sealed class DeviceHolder : ModuleBase
        {
            public DeviceHolder(string name, IEnumerable<IFaultSource> devices, ModeSelector mode, TransitionTimeouts timeouts,
                                IClock clock, IScanCycle scanCycle)
                : base(name, mode, timeouts, clock, scanCycle)
            {
                foreach (IFaultSource device in devices)
                    AddComponent(device);
            }

            protected override IEnumerable<Step> Aborting() { yield break; }
            protected override IEnumerable<Step> Homing() { yield break; }
            protected override IEnumerable<Step> Running() { yield break; }
        }

        private sealed class CapturingLog : IAlarmLog
        {
            public List<Alarm> Raised { get; } = new();
            public List<Alarm> Cleared { get; } = new();

            void IAlarmLog.Raised(Alarm alarm) => Raised.Add(alarm);
            void IAlarmLog.Cleared(Alarm alarm) => Cleared.Add(alarm);
        }
        #endregion
    }
}
