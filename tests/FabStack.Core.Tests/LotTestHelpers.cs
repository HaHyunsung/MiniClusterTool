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

    // 메모리 Process 레시피 저장소. 규칙은 DB 저장소와 같다(버전은 추가만)
    internal sealed class MemoryRecipes : IRecipeRepository
    {
        private readonly List<ProcessRecipe> items = new();

        public IReadOnlyList<string> GetNames() => items.Select(item => item.Name).Distinct().OrderBy(name => name).ToList();
        public ProcessRecipe? GetLatest(string name) => items.Where(item => item.Name == name).OrderBy(item => item.Version).LastOrDefault();
        public ProcessRecipe? Get(string name, int version) => items.FirstOrDefault(item => item.Name == name && item.Version == version);
        public IReadOnlyList<ProcessRecipe> GetVersions(string name) => items.Where(item => item.Name == name).OrderBy(item => item.Version).ToList();

        public ProcessRecipe SaveNewVersion(ProcessRecipe recipe)
        {
            ProcessRecipe saved = recipe with { Version = (GetLatest(recipe.Name)?.Version ?? 0) + 1 };
            items.Add(saved);
            return saved;
        }
    }

    internal sealed class MemoryLotRecipes : ILotRecipeRepository
    {
        private readonly List<LotRecipe> items = new();

        public IReadOnlyList<string> GetNames() => items.Select(item => item.Name).Distinct().OrderBy(name => name).ToList();
        public LotRecipe? GetLatest(string name) => items.Where(item => item.Name == name).OrderBy(item => item.Version).LastOrDefault();
        public LotRecipe? Get(string name, int version) => items.FirstOrDefault(item => item.Name == name && item.Version == version);
        public IReadOnlyList<LotRecipe> GetVersions(string name) => items.Where(item => item.Name == name).OrderBy(item => item.Version).ToList();

        public LotRecipe SaveNewVersion(LotRecipe recipe)
        {
            LotRecipe saved = recipe with { Version = (GetLatest(recipe.Name)?.Version ?? 0) + 1 };
            items.Add(saved);
            return saved;
        }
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
