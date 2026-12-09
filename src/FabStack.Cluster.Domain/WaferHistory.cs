using System;
using System.Collections.Generic;

namespace FabStack.Cluster
{
    public enum WaferResult
    {
        Processed = 0,      // 공정 완료
        Aborted = 1         // 공정 중 장비 정지
    }

    // 웨이퍼 처리 이력 한 건: 어떤 웨이퍼를 언제 어떤 레시피(버전)로 어떤 챔버에서 처리했고 결과가 무엇인지
    public sealed record WaferProcessRecord(
        string CassetteId,
        int WaferId,
        string RecipeName,
        int RecipeVersion,
        string Chamber,
        DateTimeOffset StartedAt,
        DateTimeOffset EndedAt,
        WaferResult Result);

    // 처리 이력 기록처. 스캔 스레드에서 불리므로 구현체는 기다리지 않아야 한다
    public interface IWaferHistoryLog
    {
        void Record(WaferProcessRecord record);
    }

    // 레시피 저장소. 버전은 추가만 하고 고치지 않는다(처리 이력이 당시 조건을 가리킬 수 있도록).
    // DB를 읽고 쓰므로 스캔 스레드에서 부르지 않는다(기동 시, 화면에서)
    public interface IRecipeRepository
    {
        ProcessRecipe? GetLatest(string name);
        ProcessRecipe? Get(string name, int version);
        IReadOnlyList<ProcessRecipe> GetVersions(string name);     // 오래된 버전부터
        ProcessRecipe SaveNewVersion(ProcessRecipe recipe);        // recipe.Version은 무시하고 다음 번호를 매겨 돌려준다
    }
}
