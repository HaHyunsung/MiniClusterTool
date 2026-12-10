using System;
using System.Collections.Generic;
using System.Linq;

namespace FabStack.Cluster
{
    // 레시피는 2단이다.
    // - Process 레시피: 챔버 안에서 웨이퍼 한 장을 어떻게 공정할지 (온도, 가스, 시간)
    // - Lot 레시피: 카세트 한 개를 어떻게 처리할지 (어느 슬롯에 웨이퍼가 있고, 각 웨이퍼를 어떤 Process 레시피로 어느 챔버에서)
    // 둘 다 같은 이름이라도 버전이 다르면 다른 내용이고, 한 번 저장한 버전은 바뀌지 않는다

    // 웨이퍼가 든 슬롯 한 칸의 처리 방법
    public sealed record LotSlot(
        int Slot,                       // 슬롯 번호 (1부터)
        string ProcessRecipe,           // Process 레시피 이름. 버전은 랏을 시작할 때의 최신 버전으로 고정된다
        string? Chamber = null);        // 지정 챔버 이름. null이면 자동(먼저 비는 챔버)

    public sealed record LotRecipe(
        string Name,
        IReadOnlyList<LotSlot> Slots,   // 웨이퍼가 있는 슬롯만 적는다. 적히지 않은 슬롯은 비어 있다
        int Version = 1);               // 저장소가 새 버전을 저장할 때 매긴다

    // 랏 시작에 필요한 한 벌: Lot 레시피 + 그 안에서 가리키는 Process 레시피들(시작 시점의 버전).
    // 랏이 도는 동안 레시피가 수정되어도 이 묶음은 바뀌지 않는다
    public sealed record LotJob(LotRecipe Recipe, IReadOnlyDictionary<string, ProcessRecipe> ProcessRecipes)
    {
        // Lot 레시피가 가리키는 Process 레시피를 저장소에서 최신 버전으로 읽어 묶는다.
        // 저장소에 없는 이름은 빠진 채로 묶인다(시작할 때 검증에서 걸린다). DB를 읽으므로 스캔 스레드에서 부르지 않는다
        public static LotJob Resolve(LotRecipe recipe, IRecipeRepository recipes)
        {
            Dictionary<string, ProcessRecipe> found = new();
            foreach (string name in recipe.Slots.Select(slot => slot.ProcessRecipe).Distinct())
                if (!string.IsNullOrWhiteSpace(name) && recipes.GetLatest(name) is ProcessRecipe process)
                    found.Add(name, process);

            return new LotJob(recipe, found);
        }
    }

    public enum LotState
    {
        None = 0,           // 카세트 없음 (투입 대기)
        Loaded = 1,         // 카세트 투입됨 (레시피 선택·시작 대기)
        Running = 2,        // 진행 중
        Completed = 3       // 끝남 (배출 대기)
    }

    public enum LotResult
    {
        Completed = 0,      // 전부 공정 완료
        Aborted = 1         // 일부 웨이퍼가 중단됐거나, 끝나기 전에 배출됨
    }

    public sealed record ChamberLayout(string Name, int GasCount);

    // 레시피를 검증할 때 필요한 장비 구성: 카세트 슬롯 수, 공정 챔버 이름과 가스 밸브 수
    public sealed record ToolLayout(int SlotCount, IReadOnlyList<ChamberLayout> Chambers);

    // 레시피 검증. 저장할 때와 랏을 시작할 때 같은 규칙을 쓴다. 돌려주는 목록이 비어 있으면 통과
    public static class RecipeRules
    {
        public const double MaxTemperature = 400;
        public const int MaxSteps = 20;

        public static IReadOnlyList<string> Validate(ProcessRecipe recipe, ToolLayout layout)
        {
            List<string> errors = new();

            if (string.IsNullOrWhiteSpace(recipe.Name)) errors.Add("이름이 비어 있음");
            if (double.IsNaN(recipe.Temperature) || recipe.Temperature <= 0 || recipe.Temperature > MaxTemperature)
                errors.Add($"온도는 0 초과 {MaxTemperature:F0} ℃ 이하");
            if (recipe.RampTimeout <= TimeSpan.Zero) errors.Add("승온 제한 시간은 0초 초과");

            if (recipe.Steps.Count == 0) errors.Add("스텝이 없음");
            if (recipe.Steps.Count > MaxSteps) errors.Add($"스텝은 {MaxSteps}개까지");
            for (int i = 0; i < recipe.Steps.Count; i++)
            {
                ProcessStep step = recipe.Steps[i];
                if (step.Duration <= TimeSpan.Zero) errors.Add($"스텝 {i + 1}: 시간은 0초 초과");
                if (step.GasOpen.Count != recipe.GasCount) errors.Add($"스텝 {i + 1}: 가스 수가 스텝 1과 다름");
            }
            if (recipe.Steps.Count > 0)
                foreach (ChamberLayout chamber in layout.Chambers)
                    if (recipe.GasCount != chamber.GasCount)
                        errors.Add($"가스 {recipe.GasCount}개, {chamber.Name}은 {chamber.GasCount}개");

            return errors;
        }

        // find: Process 레시피 이름으로 찾기. 없으면 null
        public static IReadOnlyList<string> Validate(LotRecipe recipe, Func<string, ProcessRecipe?> find, ToolLayout layout)
        {
            List<string> errors = new();

            if (string.IsNullOrWhiteSpace(recipe.Name)) errors.Add("이름이 비어 있음");
            if (recipe.Slots.Count == 0) errors.Add("웨이퍼가 있는 슬롯이 없음");

            HashSet<int> seen = new();
            foreach (LotSlot slot in recipe.Slots)
            {
                if (slot.Slot < 1 || slot.Slot > layout.SlotCount)
                {
                    errors.Add($"슬롯 {slot.Slot}: 카세트는 {layout.SlotCount}칸");
                    continue;
                }
                if (!seen.Add(slot.Slot))
                {
                    errors.Add($"슬롯 {slot.Slot}: 중복");
                    continue;
                }

                // 이 웨이퍼가 들어갈 수 있는 챔버: 지정이면 그 챔버, 자동이면 전부
                List<ChamberLayout> chambers = slot.Chamber is null
                    ? layout.Chambers.ToList()
                    : layout.Chambers.Where(chamber => chamber.Name == slot.Chamber).ToList();
                if (chambers.Count == 0)
                {
                    errors.Add($"슬롯 {slot.Slot}: 챔버 '{slot.Chamber}' 없음");
                    continue;
                }

                ProcessRecipe? process = string.IsNullOrWhiteSpace(slot.ProcessRecipe) ? null : find(slot.ProcessRecipe);
                if (process is null)
                {
                    errors.Add($"슬롯 {slot.Slot}: Process 레시피 '{slot.ProcessRecipe}' 없음");
                    continue;
                }

                foreach (ChamberLayout chamber in chambers)
                    if (process.GasCount != chamber.GasCount)
                        errors.Add($"슬롯 {slot.Slot}: '{process.Name}' 가스 {process.GasCount}개, {chamber.Name}은 {chamber.GasCount}개");
            }

            return errors;
        }
    }
}
