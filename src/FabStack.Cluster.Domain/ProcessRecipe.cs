using System;
using System.Collections.Generic;
using System.Linq;

namespace FabStack.Cluster
{
    // 공정 스텝 한 개: 이 가스 밸브 조합을 이 시간 동안 유지한다.
    // 스텝이 바뀔 때 닫을 밸브를 먼저 닫고 열 밸브를 연 다음부터 시간을 잰다
    public sealed record ProcessStep(
        IReadOnlyList<bool> GasOpen,    // 가스 밸브별 열림 여부. 순서와 개수는 챔버의 가스 밸브와 같아야 한다
        TimeSpan Duration)              // 유지 시간
    {
        // 목록은 내용으로 비교한다(record 기본 비교는 목록이 같은 객체인지만 본다)
        public bool Equals(ProcessStep? other) =>
            other is not null && Duration == other.Duration && GasOpen.SequenceEqual(other.GasOpen);

        public override int GetHashCode()
        {
            HashCode hash = new();
            hash.Add(Duration);
            foreach (bool open in GasOpen) hash.Add(open);
            return hash.ToHashCode();
        }

        // "O-O 2초": 가스 1·3 열림, 2초. 이력과 버전 목록에 한 줄로 보여 줄 때 쓴다
        public override string ToString() =>
            $"{string.Join("", GasOpen.Select(open => open ? "O" : "-"))} {Duration.TotalSeconds:0.#}초";
    }

    // 공정 조건 한 벌: 목표 온도 하나 + 스텝 여러 개(스텝마다 가스 밸브 조합과 유지 시간).
    // 공정 순서: 승온 → 스텝 1 → 스텝 2 → … → 가스 전부 닫기.
    // 같은 이름이라도 버전이 다르면 다른 조건이다. 한 번 저장한 버전은 바뀌지 않는다
    public sealed record ProcessRecipe(
        string Name,
        double Temperature,                 // 목표 온도. 레시피 전체에 하나
        IReadOnlyList<ProcessStep> Steps,   // 차례로 실행할 스텝
        TimeSpan RampTimeout,               // 공정 타임아웃: 목표 온도 도달까지
        int Version = 1)                    // 레시피 버전. 저장소가 새 버전을 저장할 때 매긴다
    {
        public int GasCount => Steps.Count == 0 ? 0 : Steps[0].GasOpen.Count;       // 이 레시피가 전제하는 가스 밸브 수

        public TimeSpan TotalTime => TimeSpan.FromTicks(Steps.Sum(step => step.Duration.Ticks));    // 스텝 유지 시간의 합

        public string StepsText => string.Join(" → ", Steps);                     // "O-- 2초 → --O 2초"

        // 이름과 버전을 뺀 공정 조건이 같은가
        public bool SameConditions(ProcessRecipe other) =>
            Temperature.Equals(other.Temperature) && RampTimeout == other.RampTimeout && Steps.SequenceEqual(other.Steps);

        // 스텝 목록은 내용으로 비교한다
        public bool Equals(ProcessRecipe? other) =>
            other is not null && Name == other.Name && Version == other.Version && SameConditions(other);

        public override int GetHashCode() => HashCode.Combine(Name, Version, Temperature, RampTimeout, Steps.Count);
    }
}
