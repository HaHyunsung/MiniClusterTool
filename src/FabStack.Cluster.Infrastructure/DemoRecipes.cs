using System;
using System.Collections.Generic;
using System.Linq;

namespace FabStack.Cluster.Infrastructure
{
    // 시연용 레시피 한 벌. 제어기를 처음 켤 때 DB에 이 이름이 없으면 넣어 둔다(ClusterRuntime).
    //
    // 공정은 ALD(원자층 증착) 사이클 모양이다: 전구체 → 퍼지 → 반응 가스 → 퍼지 를 되풀이한다.
    // 가스 밸브 역할: Gas1 = 전구체, Gas2 = 반응 가스, Gas3 = 퍼지 가스
    public static class DemoRecipes
    {
        public const string ProcessName = "ALD-Al2O3-200C";
        public const string LotName = "ALD-Al2O3-4W";
        public const int WaferCount = 4;
        public const int Cycles = 2;

        // 200 ℃, 한 사이클 5초(전구체 1초 → 퍼지 1.5초 → 반응 가스 1초 → 퍼지 1.5초) x 2 = 10초
        public static ProcessRecipe Process()
        {
            ProcessStep precursor = Step(1.0, gas1: true);
            ProcessStep reactant = Step(1.0, gas2: true);
            ProcessStep purge = Step(1.5, gas3: true);

            List<ProcessStep> steps = new();
            for (int cycle = 0; cycle < Cycles; cycle++)
                steps.AddRange(new[] { precursor, purge, reactant, purge });

            return new ProcessRecipe(ProcessName, Temperature: 200, Steps: steps, RampTimeout: TimeSpan.FromSeconds(15));
        }

        // 아래 슬롯 4장, 전부 위 공정으로, 챔버는 자동(먼저 비는 챔버)이라 PM 두 기를 번갈아 쓴다
        public static LotRecipe Lot() =>
            new LotRecipe(LotName, Enumerable.Range(1, WaferCount).Select(slot => new LotSlot(slot, ProcessName)).ToList());

        private static ProcessStep Step(double seconds, bool gas1 = false, bool gas2 = false, bool gas3 = false) =>
            new ProcessStep(new[] { gas1, gas2, gas3 }, TimeSpan.FromSeconds(seconds));
    }
}
