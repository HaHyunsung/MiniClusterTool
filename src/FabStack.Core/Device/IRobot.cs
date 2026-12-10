namespace FabStack.Core
{
    // 로봇이 드나드는 자리(LL, PM1 등). 이름이 같으면 같은 스테이션이다(record 값 비교)
    public sealed record RobotStation(string Name);

    public enum RobotState
    {
        Unknown = 0,    // 홈 전이거나 에러 후 등 실제 위치를 알 수 없는 경우
        Homing = 1,     // 홈 동작 중
        Moving = 2,     // Pick/Place 동작 중 (암이 Target 스테이션에 들어가 있을 수 있음)
        Ready = 3       // 암을 접고 대기 중
    }

    // 싱글 암 반송 로봇(회전 + 신축). 상하 축이 없어 스테이션마다 드나드는 높이가 하나다.
    // 카세트처럼 여러 장이 놓이는 스테이션은 그쪽에서 원하는 슬롯을 로봇 높이에 맞춰 준다(LL의 Z축).
    // 명령은 즉시 bool(수용 여부), 완료는 State로 확인
    public interface IRobot : IFaultSource, IStandStill
    {
        string Name { get; }                // 명칭
        Permissive HomePermissive { get; }  // Home 동작 전 확인하는 허용 여부
        RobotState State { get; }           // 동작 상태
        bool HasWafer { get; }              // 암 위 웨이퍼 유무
        RobotStation? Target { get; }       // 진입 중인 스테이션. 동작이 끝나면 null. 에러로 멈추면 Home 완료까지 유지

        Permissive AccessPermissive(RobotStation station);  // 스테이션별 진입 허용 여부 (게이트 열림 등)

        bool Home();                        // Home 명령 - 반환값으로 명령 수용 여부 반환
        bool Pick(RobotStation station);    // 스테이션에서 웨이퍼를 집는다. 암이 비어 있어야 한다
        bool Place(RobotStation station);   // 스테이션에 웨이퍼를 놓는다. 암에 웨이퍼가 있어야 한다
    }
}
