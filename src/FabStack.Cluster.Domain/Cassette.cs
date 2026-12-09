using System;
using System.Collections.Generic;

namespace FabStack.Cluster
{
    // 웨이퍼 카세트. 슬롯마다 웨이퍼 한 장. 꺼낸 웨이퍼는 자기 슬롯으로만 돌아온다.
    // 투입 직후에는 어느 슬롯에 웨이퍼가 있는지 모른다(매핑 센서가 없다).
    // 랏을 시작할 때 Lot 레시피의 슬롯 정보대로 채운다(Fill)
    public sealed class Cassette
    {
        #region Fields
        private readonly Wafer?[] slots;
        private readonly List<Wafer> wafers = new();
        #endregion

        #region Properties
        public string Id { get; }                           // 랏 식별자 (처리 이력에서 같은 웨이퍼 번호를 구분)
        public int SlotCount => slots.Length;
        public IReadOnlyList<Wafer?> Slots => slots;        // 지금 슬롯에 있는 웨이퍼 (비었거나 꺼내 갔으면 null)
        public IReadOnlyList<Wafer> Wafers => wafers;       // 이 카세트에 속한 전체 웨이퍼 (위치 무관, 슬롯 번호 순)

        public bool HasUnprocessed
        {
            get
            {
                foreach (Wafer wafer in wafers)
                    if (wafer.State == WaferState.Unprocessed) return true;
                return false;
            }
        }

        // 속한 웨이퍼가 전부 슬롯에 돌아와 있는가
        public bool IsFull
        {
            get
            {
                foreach (Wafer wafer in wafers)
                    if (slots[wafer.Id - 1] != wafer) return false;
                return true;
            }
        }

        // 더 할 일이 없는가: 전부 돌아와 있고 공정 전인 웨이퍼가 없다
        public bool IsComplete => wafers.Count > 0 && IsFull && !HasUnprocessed;
        #endregion

        #region Constructor
        // 빈 카세트(슬롯만 있다)
        public Cassette(int slotCount, string id = "LOT")
        {
            Id = id;
            slots = new Wafer?[slotCount];
        }
        #endregion

        #region Methods
        // 웨이퍼를 각자 번호의 슬롯에 넣는다. 랏 시작 때 한 번
        public void Fill(IEnumerable<Wafer> items)
        {
            Array.Clear(slots);
            wafers.Clear();

            foreach (Wafer wafer in items)
            {
                if (wafer.Id < 1 || wafer.Id > slots.Length) throw new ArgumentOutOfRangeException(nameof(items), $"슬롯 {wafer.Id} 없음");
                if (slots[wafer.Id - 1] is not null) throw new ArgumentException($"슬롯 {wafer.Id} 중복", nameof(items));

                slots[wafer.Id - 1] = wafer;
                wafers.Add(wafer);
            }
            wafers.Sort((a, b) => a.Id.CompareTo(b.Id));
        }

        // 그 챔버에서 공정할 수 있는 공정 전 웨이퍼 중 가장 아래 슬롯 것. 꺼내지는 않는다. 없으면 null
        public Wafer? NextUnprocessed(string chamber)
        {
            foreach (Wafer? wafer in slots)
            {
                if (wafer is null || wafer.State != WaferState.Unprocessed) continue;
                if (wafer.Chamber is null || wafer.Chamber == chamber) return wafer;
            }
            return null;
        }

        // 슬롯에서 웨이퍼를 꺼낸다. 비어 있으면 null
        public Wafer? Take(int slot)
        {
            if (slot < 1 || slot > slots.Length) return null;

            Wafer? wafer = slots[slot - 1];
            slots[slot - 1] = null;
            return wafer;
        }

        // 웨이퍼를 원래 슬롯에 되돌린다
        public void Return(Wafer wafer)
        {
            slots[wafer.Id - 1] = wafer;
        }
        #endregion
    }
}
