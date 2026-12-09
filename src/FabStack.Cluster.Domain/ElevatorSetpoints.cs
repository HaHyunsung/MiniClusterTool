using System;

namespace FabStack.Cluster
{
    // LL 카세트 엘리베이터(Z축) 위치 설정값. 단위는 mm, 원점은 0.
    // 슬롯 위치 = 그 슬롯이 로봇 핸드 높이에 오는 Z축 위치
    public sealed record ElevatorSetpoints(
        double LoadPosition,            // 카세트를 넣고 빼는 위치 (대기측 문 높이)
        double FirstSlotPosition,       // 1번 슬롯 위치
        double SlotPitch,               // 슬롯 간격
        double Tolerance)               // 이 안에 들어오면 그 위치에 있는 것으로 본다
    {
        public static ElevatorSetpoints Default { get; } = new(LoadPosition: 0, FirstSlotPosition: 20, SlotPitch: 10, Tolerance: 0.05);

        public double SlotPosition(int slot) => FirstSlotPosition + (slot - 1) * SlotPitch;

        public bool IsAt(double position, double target) => Math.Abs(position - target) <= Tolerance;

        // 그 위치에 맞춰진 슬롯 번호. 어느 슬롯 위치도 아니면 null
        public int? SlotAt(double position, int slotCount)
        {
            int slot = (int)Math.Round((position - FirstSlotPosition) / SlotPitch) + 1;
            return slot >= 1 && slot <= slotCount && IsAt(position, SlotPosition(slot)) ? slot : null;
        }
    }
}
