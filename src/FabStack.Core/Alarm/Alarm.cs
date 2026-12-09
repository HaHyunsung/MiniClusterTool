using System;

namespace FabStack.Core
{
    public enum AlarmSeverity
    {
        Warning = 0,    // 알리기만 한다
        Alarm = 1,      // 해당 모듈이 정지한다
        Fatal = 2       // 장비 전체를 즉시 세워야 하는 상황 (통신 단절 등)
    }

    // 알람 한 건. 발생 때 만들어지고, 해제되면 같은 Id에 ClearedAt이 채워진 사본이 나온다
    public sealed record Alarm(
        Guid Id,
        string Code,                    // "ValveFault.OpenTimeout" 처럼 Fault 코드 enum의 타입 이름 + 값
        string Source,                  // 발생 위치 (Fault.Source)
        AlarmSeverity Severity,
        string Message,
        DateTimeOffset RaisedAt)
    {
        public DateTimeOffset? ClearedAt { get; init; }
        public bool IsActive => ClearedAt is null;
    }

    // 알람 기록처. 스캔 스레드에서 불리므로 구현체는 기다리지 않아야 한다(큐에 넣고 바로 돌아온다).
    // Core는 기록처가 DB인지 파일인지 모른다
    public interface IAlarmLog
    {
        void Raised(Alarm alarm);
        void Cleared(Alarm alarm);
    }
}
