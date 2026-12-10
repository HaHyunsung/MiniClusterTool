namespace FabStack.Core
{
    public enum HeaterState
    {
        Unknown = 0,    // 에러 후 등 실제 상태를 알 수 없는 경우
        Off = 1,        // 출력 꺼짐
        Ramping = 2,    // 목표 온도로 접근 중
        AtTarget = 3    // 목표 온도 도달 (허용 오차 이내)
    }

    // 명령은 즉시 bool(수용 여부), 도달 여부는 State로 확인.
    // 승온 시간 초과는 장치가 아니라 공정 스텝 타임아웃이 잡는다(레시피마다 허용 시간이 다르므로)
    public interface IHeater : IFaultSource
    {
        string Name { get; }                // 명칭
        Permissive OnPermissive { get; }    // On 동작 전 확인하는 허용 여부
        HeaterState State { get; }          // 동작 상태
        double Temperature { get; }         // 현재 온도
        double Target { get; }              // 목표 온도

        bool On(double target);             // 목표 온도로 가열 시작 - 반환값으로 명령 수용 여부 반환
        bool Off();                         // 출력 끄기 - 반환값으로 명령 수용 여부 반환
    }
}
