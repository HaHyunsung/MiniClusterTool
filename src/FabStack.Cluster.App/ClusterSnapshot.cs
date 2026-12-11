using System;
using System.Collections.Generic;
using FabStack.Core;

namespace FabStack.Cluster.App
{
    // 화면 표시용 스냅샷. 스캔 사이(lock 안)에서 한 번에 복사해 만든 불변 값이라
    // UI 스레드가 스캔과 상관없이 마음대로 읽을 수 있다(PLC로 치면 HMI가 한 주기에 읽어 간 태그 묶음).

    public enum DeviceKind
    {
        Valve,
        Pump,
        Sensor,
        Heater,
        Robot,
        Axis
    }

    public enum DeviceAction
    {
        Open,
        Close,
        Run,
        Stop,
        On,
        Off,
        Home,
        Pick,
        Place,
        MoveToLoad,     // 축: 로드 위치로
        MoveToSlot      // 축: 지정 슬롯 위치로 (Target = 슬롯 번호)
    }

    // 챔버의 진공 단계. 화면이 챔버 테두리 색으로 보여 준다
    public enum VacuumLevel
    {
        Unknown,        // 압력을 아직 모른다 (장비와 통신 전)
        Atmosphere,     // 대기압 (대기 기준 이상)
        LowVacuum,      // 저진공: 대기 기준과 진공 기준 사이 (펌핑·벤트 중이거나 그 사이에 멈춘 상태)
        HighVacuum      // 고진공: 진공 기준 이하 (게이트를 열 수 있는 압력)
    }

    public enum ToolCommand
    {
        ClearFault,
        Abort,
        Home,
        Run,
        Stop
    }

    // 수동 조작 한 건. Station은 로봇 Pick/Place, Target은 히터 On(목표 온도)과 축 MoveToSlot(슬롯 번호)에만 쓴다
    public sealed record DeviceCommand(string Device, DeviceAction Action, string? Station = null, double? Target = null);

    // 명령 결과. 거부면 Message에 사유
    public sealed record CommandResult(bool Accepted, string Message);

    // 장치의 조작 버튼 하나. Allowed가 false면 BlockedReason에 막힌 이유
    public sealed record DeviceActionSnapshot(DeviceCommand Command, string Label, bool Allowed, string BlockedReason);

    public sealed record DeviceSnapshot(string Name, DeviceKind Kind, string State, string? Fault, IReadOnlyList<DeviceActionSnapshot> Actions);

    public sealed record GateSnapshot(string Name, ValveState State, bool Faulted);

    // 모듈 공통: 운전 상태 + 챔버 + 안에 있는 웨이퍼 + 장치 목록
    public sealed record ModuleSnapshot(
        string Name,
        OperationState State,
        string? Step,                   // 진행 중인 시퀀스 스텝 이름
        string? Fault,
        double Pressure,
        VacuumLevel Vacuum,
        PumpState Pump,
        GateSnapshot PumpValve,
        GateSnapshot VentValve,
        int? WaferId,                   // 안에 있는 웨이퍼 번호. 없으면 null (LL은 카세트가 들어가므로 항상 null)
        WaferState? WaferState,
        IReadOnlyList<DeviceSnapshot> Devices);

    // LL 카세트 리프트(Z축). Slot은 지금 로봇 높이에 맞춰진 슬롯 번호(정지해 있고 슬롯 위치일 때만)
    public sealed record LiftSnapshot(AxisState State, double Position, int? Slot, bool AtLoadPosition, bool Faulted);

    public sealed record LoadLockSnapshot(ModuleSnapshot Module, GateSnapshot AtmGate, GateSnapshot VacGate, LiftSnapshot Lift);

    // Module.WaferId는 로봇 암 위 웨이퍼 번호(이송 요청으로 집은 경우에만 안다)
    public sealed record TransferSnapshot(ModuleSnapshot Module, RobotState Robot, bool RobotHasWafer, bool RobotFaulted, string? RobotTarget);

    public sealed record ProcessChamberSnapshot(
        ModuleSnapshot Module,
        GateSnapshot Gate,
        IReadOnlyList<GateSnapshot> GasValves,
        double Temperature,
        double TargetTemperature,
        HeaterState Heater,
        bool Processing,                // 공정 요청 처리 중
        int ProcessCount,
        ProcessProgress? Progress = null);      // 처리 중이거나 방금 끝낸 공정의 진행 상황. 없으면 null

    // 카세트 슬롯 한 칸. HasWafer가 false면 빈 슬롯, Present가 false면 그 웨이퍼가 장비 안에 나가 있다
    public sealed record SlotSnapshot(
        int Number,
        bool HasWafer,
        bool Present,
        WaferState State,
        string Recipe,                  // 이 웨이퍼의 Process 레시피 "이름 v버전". 빈 슬롯이면 ""
        string Chamber,                 // 지정 챔버 이름, 자동이면 "자동". 빈 슬롯이면 ""
        string ProcessedBy = "");       // 공정을 마친 챔버 이름. 아직이면 ""

    // 랏(LL 안의 카세트) 상태와 랏 조작 가능 여부. 막혀 있으면 Blocked에 이유
    public sealed record LotSnapshot(
        LotState State,
        string LotId,                   // 카세트가 없으면 ""
        string RecipeName,              // 시작한 Lot 레시피. 시작 전이면 ""
        int RecipeVersion,
        IReadOnlyList<SlotSnapshot> Slots,      // 카세트가 없어도 슬롯 수만큼 (전부 빈 슬롯)
        bool CanLoad,
        string LoadBlocked,
        bool CanStart,                  // 레시피와 무관한 조건만 본다. 레시피 검증은 시작을 누를 때 한다
        string StartBlocked,
        bool CanUnload,
        string UnloadBlocked,
        bool Recovering = false,        // Abort로 멈춘 랏. 다시 Run하면 웨이퍼를 회수하고 랏을 끝낸다
        bool CanReset = false,          // 데이터 리셋 가능 여부와 막힌 이유
        string ResetBlocked = "",
        DateTimeOffset? StartedAt = null,       // 랏을 시작한 시각. 시작 전이면 null
        TimeSpan? Elapsed = null);              // 시작부터 흐른 시간. 끝난 랏은 걸린 시간

    public sealed record ToolSnapshot(OperationState State, string? Step, string? Fault, bool CanHome, bool CanRun, bool CanStop,
                                      string RunBlocked);      // Run이 장비 조건으로 막혀 있으면 그 이유

    public sealed record ClusterSnapshot(
        bool Connected,
        OperationMode Mode,
        ToolSnapshot Tool,
        LotSnapshot Lot,
        LoadLockSnapshot LoadLock,
        TransferSnapshot Transfer,
        IReadOnlyList<ProcessChamberSnapshot> Chambers,
        IReadOnlyList<Alarm> Alarms);
}
