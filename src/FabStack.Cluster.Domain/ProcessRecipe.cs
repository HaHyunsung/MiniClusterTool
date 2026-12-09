using System;
using System.Collections.Generic;

namespace FabStack.Cluster
{
    // 공정 조건 한 벌: 가스 밸브 조합 + 목표 온도 + 유지 시간.
    // 같은 이름이라도 버전이 다르면 다른 조건이다. 한 번 저장한 버전은 바뀌지 않는다
    public sealed record ProcessRecipe(
        string Name,
        double Temperature,             // 목표 온도
        IReadOnlyList<bool> GasOpen,    // 가스 밸브별 열림 여부. 순서와 개수는 챔버의 가스 밸브와 같아야 한다
        TimeSpan HoldTime,              // 가스를 연 뒤 유지 시간
        TimeSpan RampTimeout,           // 공정 타임아웃: 목표 온도 도달까지
        int Version = 1);               // 레시피 버전. 저장소가 새 버전을 저장할 때 매긴다
}
