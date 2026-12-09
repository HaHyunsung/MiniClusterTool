namespace FabStack.Cluster
{
    public enum WaferState
    {
        Unprocessed = 0,    // 공정 전
        Processing = 1,     // 공정 챔버에서 공정 중
        Processed = 2       // 공정 완료
    }

    // 웨이퍼 한 장. 어디에 있는지는 웨이퍼가 아니라 자리(카세트 슬롯, LL, PM)가 들고 있다
    public sealed class Wafer
    {
        #region Properties
        public int Id { get; }                              // 카세트 슬롯 번호와 같다 (1부터)
        public WaferState State { get; set; }
        public string? ProcessedBy { get; set; }            // 공정한 챔버 이름
        #endregion

        #region Constructor
        public Wafer(int id)
        {
            Id = id;
        }
        #endregion
    }
}
