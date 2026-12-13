using System;
using System.Collections.Generic;
using FabStack.Core;

namespace FabStack.Cluster
{
    public enum WaferResult
    {
        Processed = 0,      // 공정 완료
        Aborted = 1         // 공정 중 장비 정지
    }

    // 웨이퍼 처리 이력 한 건: 어떤 웨이퍼를 언제 어떤 레시피(버전)로 어떤 챔버에서 처리했고 결과가 무엇인지
    public sealed record WaferProcessRecord(
        string LotId,
        int WaferId,
        string RecipeName,
        int RecipeVersion,
        string Chamber,
        DateTimeOffset StartedAt,
        DateTimeOffset EndedAt,
        WaferResult Result);

    // 랏 이력 한 건: 어떤 랏을 어떤 Lot 레시피(버전)로 언제 시작해 언제 끝냈고 몇 장을 처리했는지
    public sealed record LotRecord(
        string LotId,
        string RecipeName,
        int RecipeVersion,
        int WaferCount,             // 랏에 든 웨이퍼 수
        int ProcessedCount,         // 그중 공정을 마친 수
        DateTimeOffset StartedAt,
        DateTimeOffset EndedAt,
        LotResult Result);

    // 처리 이력 기록처. 스캔 스레드에서 불리므로 구현체는 기다리지 않아야 한다
    public interface IProcessHistoryLog
    {
        void Record(WaferProcessRecord record);
        void Record(LotRecord record);
    }

    // 레시피 삭제 결과
    public enum RecipeDeleteResult
    {
        NotFound = 0,       // 그 이름의 레시피가 없음(이미 삭제됨)
        Removed = 1,        // 이력이 참조하지 않아 버전 기록까지 지움
        Hidden = 2          // 이력이 참조해 목록에서만 뺌. 버전 기록은 남는다
    }

    // Process 레시피 저장소. 버전은 추가만 하고 고치지 않는다(처리 이력이 당시 조건을 가리킬 수 있도록).
    // 삭제는 숨김이다: 목록(GetNames, GetLatest, GetVersions)에서 빠지고 새 랏에 쓸 수 없지만,
    // 이력이 참조하는 버전 기록은 남아 Get(name, version)으로 계속 읽힌다. 참조가 없으면 실제로 지운다.
    // 삭제한 이름으로 다시 저장하면 숨김이 풀리고 버전 번호가 이어진다(실제로 지워진 뒤라면 1부터).
    // DB를 읽고 쓰므로 스캔 스레드에서 부르지 않는다(기동 시, 화면에서)
    public interface IRecipeRepository
    {
        IReadOnlyList<string> GetNames();                           // 이름 순. 삭제한 것은 빠진다
        ProcessRecipe? GetLatest(string name);                      // 삭제한 이름이면 null
        ProcessRecipe? Get(string name, int version);               // 이력 조회용. 삭제(숨김)한 레시피의 버전도 돌려준다
        IReadOnlyList<ProcessRecipe> GetVersions(string name);     // 오래된 버전부터. 삭제한 이름이면 빈 목록
        ProcessRecipe SaveNewVersion(ProcessRecipe recipe);        // recipe.Version은 무시하고 다음 번호를 매겨 돌려준다
        RecipeDeleteResult Delete(string name);
    }

    // Lot 레시피 저장소. 규칙은 Process 레시피와 같다
    public interface ILotRecipeRepository
    {
        IReadOnlyList<string> GetNames();
        LotRecipe? GetLatest(string name);
        LotRecipe? Get(string name, int version);
        IReadOnlyList<LotRecipe> GetVersions(string name);
        LotRecipe SaveNewVersion(LotRecipe recipe);
        RecipeDeleteResult Delete(string name);
        IReadOnlyList<string> GetNamesUsing(string processRecipe);  // 최신 버전이 그 Process 레시피를 쓰는 Lot 레시피 이름(삭제한 것 제외)
    }

    // 처리 이력 한 건과 그때 쓴 레시피 조건(버전 행 그대로)
    public sealed record WaferHistoryEntry(
        string LotId,
        int WaferId,
        string Chamber,
        DateTimeOffset StartedAt,
        DateTimeOffset EndedAt,
        WaferResult Result,
        ProcessRecipe? Recipe);

    // 이력 조회. 화면과 테스트에서 쓴다(스캔 스레드에서 부르지 않는다). 전부 최근 것부터 돌려준다
    public interface IHistoryQueries
    {
        IReadOnlyList<Alarm> GetActiveAlarms();
        IReadOnlyList<Alarm> GetAlarms(DateTimeOffset from, DateTimeOffset to);
        IReadOnlyList<LotRecord> GetLots(DateTimeOffset from, DateTimeOffset to);
        IReadOnlyList<WaferHistoryEntry> GetWafers(DateTimeOffset from, DateTimeOffset to);
        IReadOnlyList<WaferHistoryEntry> GetRecentWafers(int count);
    }
}
