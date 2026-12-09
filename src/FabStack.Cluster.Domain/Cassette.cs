using System;
using System.Collections.Generic;

namespace FabStack.Cluster
{
    // 웨이퍼 카세트. 슬롯마다 웨이퍼 한 장. 꺼낸 웨이퍼는 자기 슬롯으로만 돌아온다
    public sealed class Cassette
    {
        #region Fields
        private readonly Wafer?[] slots;
        private readonly List<Wafer> wafers = new();
        #endregion

        #region Properties
        public string Id { get; }                           // 카세트 식별자 (처리 이력에서 같은 웨이퍼 번호를 구분)
        public IReadOnlyList<Wafer?> Slots => slots;        // 지금 슬롯에 있는 웨이퍼 (꺼내 갔으면 null)
        public IReadOnlyList<Wafer> Wafers => wafers;       // 이 카세트에 속한 전체 웨이퍼 (위치 무관)

        public bool HasUnprocessed
        {
            get
            {
                foreach (Wafer? wafer in slots)
                    if (wafer is not null && wafer.State == WaferState.Unprocessed) return true;
                return false;
            }
        }

        // 전부 슬롯에 돌아와 있는가
        public bool IsFull
        {
            get
            {
                foreach (Wafer? wafer in slots)
                    if (wafer is null) return false;
                return true;
            }
        }

        // 전부 공정을 마치고 돌아왔는가
        public bool IsComplete
        {
            get
            {
                foreach (Wafer? wafer in slots)
                    if (wafer is null || wafer.State != WaferState.Processed) return false;
                return true;
            }
        }
        #endregion

        #region Constructor
        public Cassette(int slotCount, string id = "CST")
        {
            Id = id;
            slots = new Wafer?[slotCount];
            for (int i = 0; i < slotCount; i++)
            {
                Wafer wafer = new Wafer(i + 1);
                slots[i] = wafer;
                wafers.Add(wafer);
            }
        }
        #endregion

        #region Methods
        // 아래 슬롯부터 공정 전 웨이퍼를 꺼낸다. 없으면 null
        public Wafer? TakeNextUnprocessed()
        {
            for (int i = 0; i < slots.Length; i++)
            {
                Wafer? wafer = slots[i];
                if (wafer is not null && wafer.State == WaferState.Unprocessed)
                {
                    slots[i] = null;
                    return wafer;
                }
            }
            return null;
        }

        // 웨이퍼를 원래 슬롯에 되돌린다
        public void Return(Wafer wafer)
        {
            slots[wafer.Id - 1] = wafer;
        }
        #endregion
    }
}
