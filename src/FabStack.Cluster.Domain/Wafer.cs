namespace FabStack.Cluster
{
    public enum WaferState
    {
        Unprocessed = 0,    // 공정 전
        Processing = 1,     // 공정 챔버에서 공정 중
        Processed = 2,      // 공정 완료
        Aborted = 3         // 공정 중 장비가 멈춰 중단됨 (다시 공정하지 않고 카세트로 되돌린다)
    }

    // 웨이퍼 한 장. 어디에 있는지는 웨이퍼가 아니라 자리(카세트 슬롯, PM)가 들고 있다.
    // 어떤 조건으로 어느 챔버에서 공정할지는 랏을 시작할 때 Lot 레시피로 정해져 바뀌지 않는다
    public sealed class Wafer
    {
        #region Properties
        public int Id { get; }                              // 카세트 슬롯 번호와 같다 (1부터)
        public ProcessRecipe Recipe { get; }                // 이 웨이퍼의 공정 조건 (랏 시작 시점의 버전으로 고정)
        public string? Chamber { get; }                     // 지정 챔버 이름. null이면 자동(먼저 비는 챔버)
        public WaferState State { get; set; }
        public string? ProcessedBy { get; set; }            // 공정한 챔버 이름
        #endregion

        #region Constructor
        public Wafer(int id, ProcessRecipe recipe, string? chamber = null)
        {
            Id = id;
            Recipe = recipe;
            Chamber = chamber;
        }
        #endregion
    }
}
