using System;
using System.Collections.Generic;

namespace FabStack.Core
{
    // 장비의 Fault를 알람으로 바꾼다. 스캔마다 감시 대상 아래 모든 Fault를 모아
    // 새로 생긴 것은 발생, 사라진 것은 해제로 기록한다(발생과 해제가 쌍을 이룬다).
    //
    // 장치의 Fault를 모듈이 그대로 물려받으므로(같은 Source·Code) 출처와 코드가 같으면 한 건으로 센다.
    // 감시 대상보다 나중에 만들어야(= 나중에 스캔되어야) 이번 스캔의 Fault를 본다.
    //
    // 원인이 하나인데 장치마다 Fault가 생기는 경우(통신 단절 등)는 alarmOf로 한 건으로 모은다.
    // 장치의 Fault 자체는 그대로 두므로 모듈이 서는 동작은 바뀌지 않는다.
    public sealed class AlarmManager
    {
        #region Fields
        private readonly IReadOnlyList<IFaultSource> roots;
        private readonly Func<Fault, AlarmSeverity> severityOf;
        private readonly Func<Fault, Fault>? alarmOf;
        private readonly IAlarmLog? log;
        private readonly IClock clock;
        private readonly Dictionary<string, Alarm> active = new();     // 키: Source|Code
        private readonly List<Alarm> recent = new();                    // 해제된 알람 (최근 것부터, 최대 RecentLimit개)
        private const int RecentLimit = 100;
        #endregion

        #region Properties
        public IReadOnlyCollection<Alarm> Active => active.Values;
        public IReadOnlyList<Alarm> Recent => recent;
        #endregion

        #region Constructor
        // severityOf: Fault별 심각도. 장비마다 다르므로 조립할 때 정한다
        // alarmOf: Fault를 알람으로 남길 모양으로 바꾼다. 여러 Fault가 같은 Source·Code로 바뀌면 알람은 한 건이 된다
        public AlarmManager(IReadOnlyList<IFaultSource> roots, Func<Fault, AlarmSeverity> severityOf, IAlarmLog? log,
                            IClock clock, IScanCycle scanCycle, Func<Fault, Fault>? alarmOf = null)
        {
            this.roots = roots;
            this.severityOf = severityOf;
            this.alarmOf = alarmOf;
            this.log = log;
            this.clock = clock;

            scanCycle.Register(Scan);
        }
        #endregion

        #region Methods
        public static string CodeOf(Fault fault) => $"{fault.Code.GetType().Name}.{fault.Code}";

        private static string KeyOf(Fault fault) => $"{fault.Source}|{CodeOf(fault)}";

        // 모듈이면 하위 장치까지 내려가며 Fault를 모은다
        private void Collect(IFaultSource source, Dictionary<string, Fault> faults)
        {
            if (source.Fault is Fault fault)
            {
                if (alarmOf is not null) fault = alarmOf(fault);
                faults.TryAdd(KeyOf(fault), fault);
            }

            if (source is ModuleBase module)
                foreach (IFaultSource component in module.Components)
                    Collect(component, faults);
        }

        private void Scan()
        {
            Dictionary<string, Fault> current = new();
            foreach (IFaultSource root in roots)
                Collect(root, current);

            DateTimeOffset now = clock.Now;

            // 1) 사라진 것: 해제
            List<string> cleared = new();
            foreach (KeyValuePair<string, Alarm> pair in active)
                if (!current.ContainsKey(pair.Key)) cleared.Add(pair.Key);

            foreach (string key in cleared)
            {
                Alarm alarm = active[key] with { ClearedAt = now };
                active.Remove(key);
                recent.Insert(0, alarm);
                if (recent.Count > RecentLimit) recent.RemoveAt(recent.Count - 1);
                log?.Cleared(alarm);
            }

            // 2) 새로 생긴 것: 발생
            foreach (KeyValuePair<string, Fault> pair in current)
            {
                if (active.ContainsKey(pair.Key)) continue;

                Fault fault = pair.Value;
                Alarm alarm = new Alarm(Guid.NewGuid(), CodeOf(fault), fault.Source, severityOf(fault), fault.Message, now);
                active.Add(pair.Key, alarm);
                log?.Raised(alarm);
            }
        }
        #endregion
    }
}
