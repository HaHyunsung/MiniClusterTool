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
        Robot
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
        Place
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

    // 수동 조작 한 건. Station은 로봇 Pick/Place, Target은 히터 On에만 쓴다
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
        int? WaferId,                   // 안에 있는 웨이퍼 번호. 없으면 null
        WaferState? WaferState,
        IReadOnlyList<DeviceSnapshot> Devices);

    public sealed record LoadLockSnapshot(ModuleSnapshot Module, GateSnapshot AtmGate, GateSnapshot VacGate);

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
        int ProcessCount);

    // 카세트 슬롯 한 칸. Present가 false면 웨이퍼가 장비 안에 나가 있다
    public sealed record SlotSnapshot(int Number, bool Present, WaferState State);

    public sealed record ToolSnapshot(OperationState State, string? Step, string? Fault, bool CanHome, bool CanRun, bool CanStop);

    public sealed record ClusterSnapshot(
        bool Connected,
        OperationMode Mode,
        ToolSnapshot Tool,
        string RecipeName,
        int RecipeVersion,
        string CassetteId,
        IReadOnlyList<SlotSnapshot> Slots,
        LoadLockSnapshot LoadLock,
        TransferSnapshot Transfer,
        IReadOnlyList<ProcessChamberSnapshot> Chambers,
        IReadOnlyList<Alarm> Alarms);
}
