namespace FabStack.Core
{
    public enum AxisState
    {
        Unknown = 0,    // 원점 복귀 전이거나 에러 후 등 현재 위치를 믿을 수 없는 경우
        Homing = 1,     // 원점 복귀 중
        Moving = 2,     // 목표 위치로 이동 중
        Ready = 3       // 원점 복귀를 마쳤고 정지해 있음
    }

    // 위치 제어 서보 축 하나. 위치 단위는 mm.
    // 명령은 즉시 bool(수용 여부), 도착은 State와 Position으로 확인.
    // 이동 범위(소프트 리밋)는 축(드라이브)이 알고 있고, 범위를 벗어난 목표는 거부한다
    public interface IServoAxis : IFaultSource, IStandStill
    {
        string Name { get; }                // 명칭
        Permissive MovePermissive { get; }  // Home/MoveTo 전 확인하는 허용 여부 (지금 움직여도 되는가)
        AxisState State { get; }            // 동작 상태
        double Position { get; }            // 현재 위치
        double Target { get; }              // 마지막으로 명령받은 목표 위치

        bool Home();                        // 원점 복귀. 끝나면 원점(0)에서 Ready - 반환값으로 명령 수용 여부 반환
        bool MoveTo(double position);       // 절대 위치 이동. 원점 복귀를 마친 뒤에만 받는다 - 반환값으로 명령 수용 여부 반환
        bool Stop();                        // 그 자리에 정지. 원점 복귀 중에 세우면 Unknown으로 돌아간다 - 반환값으로 명령 수용 여부 반환
    }
}
