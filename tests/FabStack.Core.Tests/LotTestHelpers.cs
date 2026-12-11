using System;
using System.Collections.Generic;
using System.Linq;
using FabStack.Cluster;

namespace FabStack.Core.Tests
{
    // 랏 테스트 공통 도구: 레시피 묶음 만들기, 메모리 저장소, 이력 수집
    internal static class TestLots
    {
        public static ProcessRecipe Process(string name = "Test", double holdSeconds = 0.3, int version = 1) =>
            new ProcessRecipe(name, Temperature: 200,
                              Steps: new[] { new ProcessStep(new[] { true, false, true }, TimeSpan.FromSeconds(holdSeconds)) },
                              RampTimeout: TimeSpan.FromSeconds(10), Version: version);

        // 1번부터 waferCount번 슬롯까지 같은 Process 레시피. chamber로 슬롯별 지정 챔버를 줄 수 있다(null이면 자동)
        public static LotJob Job(int waferCount, ProcessRecipe process, Func<int, string?>? chamber = null, string name = "Lot", int version = 1) =>
            Job(Enumerable.Range(1, waferCount), process, chamber, name, version);

        public static LotJob Job(IEnumerable<int> slots, ProcessRecipe process, Func<int, string?>? chamber = null, string name = "Lot", int version = 1)
        {
            LotRecipe recipe = new LotRecipe(name, slots.Select(slot => new LotSlot(slot, process.Name, chamber?.Invoke(slot))).ToList(), version);
            return new LotJob(recipe, new Dictionary<string, ProcessRecipe> { [process.Name] = process });
        }
    }

    internal sealed class CapturingHistory : IProcessHistoryLog
    {
        public List<WaferProcessRecord> Wafers { get; } = new();
        public List<LotRecord> Lots { get; } = new();
        public void Record(WaferProcessRecord record) => Wafers.Add(record);
        public void Record(LotRecord record) => Lots.Add(record);
    }

    // 메모리 Process 레시피 저장소. 규칙은 DB 저장소와 같다(버전은 추가만, 삭제는 숨김).
    // 이력이 없는 저장소라서 삭제 결과는 항상 Hidden이고, 숨긴 이름으로 다시 저장하면 버전이 이어진다
    internal sealed class MemoryRecipes : IRecipeRepository
    {
        private readonly List<ProcessRecipe> items = new();
        private readonly HashSet<string> deleted = new();

        public IReadOnlyList<string> GetNames() =>
            items.Select(item => item.Name).Where(name => !deleted.Contains(name)).Distinct().OrderBy(name => name).ToList();
        public ProcessRecipe? GetLatest(string name) => deleted.Contains(name) ? null : Latest(name);
        public ProcessRecipe? Get(string name, int version) => items.FirstOrDefault(item => item.Name == name && item.Version == version);
        public IReadOnlyList<ProcessRecipe> GetVersions(string name) =>
            deleted.Contains(name) ? new List<ProcessRecipe>() : items.Where(item => item.Name == name).OrderBy(item => item.Version).ToList();

        public ProcessRecipe SaveNewVersion(ProcessRecipe recipe)
        {
            ProcessRecipe saved = recipe with { Version = (Latest(recipe.Name)?.Version ?? 0) + 1 };
            items.Add(saved);
            deleted.Remove(recipe.Name);
            return saved;
        }

        public RecipeDeleteResult Delete(string name) =>
            GetLatest(name) is null ? RecipeDeleteResult.NotFound
            : deleted.Add(name) ? RecipeDeleteResult.Hidden : RecipeDeleteResult.NotFound;

        private ProcessRecipe? Latest(string name) => items.Where(item => item.Name == name).OrderBy(item => item.Version).LastOrDefault();
    }

    internal sealed class MemoryLotRecipes : ILotRecipeRepository
    {
        private readonly List<LotRecipe> items = new();
        private readonly HashSet<string> deleted = new();

        public IReadOnlyList<string> GetNames() =>
            items.Select(item => item.Name).Where(name => !deleted.Contains(name)).Distinct().OrderBy(name => name).ToList();
        public LotRecipe? GetLatest(string name) => deleted.Contains(name) ? null : Latest(name);
        public LotRecipe? Get(string name, int version) => items.FirstOrDefault(item => item.Name == name && item.Version == version);
        public IReadOnlyList<LotRecipe> GetVersions(string name) =>
            deleted.Contains(name) ? new List<LotRecipe>() : items.Where(item => item.Name == name).OrderBy(item => item.Version).ToList();

        public LotRecipe SaveNewVersion(LotRecipe recipe)
        {
            LotRecipe saved = recipe with { Version = (Latest(recipe.Name)?.Version ?? 0) + 1 };
            items.Add(saved);
            deleted.Remove(recipe.Name);
            return saved;
        }

        public RecipeDeleteResult Delete(string name) =>
            GetLatest(name) is null ? RecipeDeleteResult.NotFound
            : deleted.Add(name) ? RecipeDeleteResult.Hidden : RecipeDeleteResult.NotFound;

        public IReadOnlyList<string> GetNamesUsing(string processRecipe) =>
            GetNames().Where(name => GetLatest(name)!.Slots.Any(slot => slot.ProcessRecipe == processRecipe)).ToList();

        private LotRecipe? Latest(string name) => items.Where(item => item.Name == name).OrderBy(item => item.Version).LastOrDefault();
    }

    // 정해 둔 이력을 돌려주는 조회. 기간은 보지 않고 부른 횟수만 센다
    internal sealed class FakeHistoryQueries : IHistoryQueries
    {
        public List<Alarm> Alarms { get; } = new();
        public List<LotRecord> Lots { get; } = new();
        public List<WaferHistoryEntry> Wafers { get; } = new();
        public int Calls { get; private set; }

        public IReadOnlyList<Alarm> GetActiveAlarms() => Alarms.Where(alarm => alarm.IsActive).ToList();

        public IReadOnlyList<Alarm> GetAlarms(DateTimeOffset from, DateTimeOffset to)
        {
            Calls++;
            return Alarms.ToList();
        }

        public IReadOnlyList<LotRecord> GetLots(DateTimeOffset from, DateTimeOffset to) => Lots.ToList();
        public IReadOnlyList<WaferHistoryEntry> GetWafers(DateTimeOffset from, DateTimeOffset to) => Wafers.ToList();
        public IReadOnlyList<WaferHistoryEntry> GetRecentWafers(int count) => Wafers.Take(count).ToList();
    }
}
