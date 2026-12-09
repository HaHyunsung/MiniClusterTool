using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using FabStack.Core;

namespace FabStack.Cluster.App.ViewModels
{
    // 장치의 조작 버튼 하나. 인터락에 걸리면 꺼지고 BlockedReason에 이유가 들어간다
    public sealed class DeviceActionViewModel : ObservableObject
    {
        #region Fields
        private bool isAllowed;
        private string blockedReason = "";
        #endregion

        #region Properties
        public string Label { get; }
        public RelayCommand Command { get; }

        public bool IsAllowed
        {
            get => isAllowed;
            private set
            {
                if (SetProperty(ref isAllowed, value)) Command.RaiseCanExecuteChanged();
            }
        }

        public string BlockedReason { get => blockedReason; private set => SetProperty(ref blockedReason, value); }
        #endregion

        #region Constructor
        public DeviceActionViewModel(string label, Action execute)
        {
            Label = label;
            Command = new RelayCommand(execute, () => IsAllowed);
        }
        #endregion

        #region Methods
        public void Apply(DeviceActionSnapshot snapshot)
        {
            IsAllowed = snapshot.Allowed;
            BlockedReason = snapshot.BlockedReason;
        }
        #endregion
    }

    // 장치 한 줄: 이름, 상태, 조작 버튼들
    public sealed class DeviceViewModel : ObservableObject
    {
        #region Fields
        private string state = "";
        private bool hasFault;
        private string faultText = "";
        private string blockedSummary = "";
        #endregion

        #region Properties
        public string Name { get; }
        public DeviceKind Kind { get; }
        public IReadOnlyList<DeviceActionViewModel> Actions { get; }
        public string State { get => state; private set => SetProperty(ref state, value); }
        public bool HasFault { get => hasFault; private set => SetProperty(ref hasFault, value); }
        public string FaultText { get => faultText; private set => SetProperty(ref faultText, value); }
        public string BlockedSummary { get => blockedSummary; private set => SetProperty(ref blockedSummary, value); }  // 꺼진 버튼의 이유 모음
        #endregion

        #region Constructor
        public DeviceViewModel(DeviceSnapshot snapshot, Action<DeviceCommand> execute)
        {
            Name = snapshot.Name;
            Kind = snapshot.Kind;
            Actions = snapshot.Actions.Select(action => new DeviceActionViewModel(action.Label, () => execute(action.Command))).ToList();
            Apply(snapshot);
        }
        #endregion

        #region Methods
        public void Apply(DeviceSnapshot snapshot)
        {
            State = snapshot.State;
            HasFault = snapshot.Fault is not null;
            FaultText = snapshot.Fault ?? "";
            for (int i = 0; i < Actions.Count; i++)
                Actions[i].Apply(snapshot.Actions[i]);
            BlockedSummary = Summarize(snapshot.Actions);
        }

        // 버튼이 전부 같은 이유로 막혔으면 이유만 한 번, 아니면 이유가 같은 버튼끼리 묶어 어느 버튼인지 붙여서 적는다
        private static string Summarize(IReadOnlyList<DeviceActionSnapshot> actions)
        {
            List<DeviceActionSnapshot> blocked = actions.Where(action => !action.Allowed).ToList();
            if (blocked.Count == 0) return "";
            if (blocked.Count == actions.Count && blocked.All(action => action.BlockedReason == blocked[0].BlockedReason))
                return blocked[0].BlockedReason;
            return string.Join("   ", blocked.GroupBy(action => action.BlockedReason)
                                             .Select(group => $"{string.Join(", ", group.Select(action => action.Label))}: {group.Key}"));
        }
        #endregion
    }

    public sealed class ManualModuleViewModel
    {
        #region Properties
        public string Name { get; }
        public ObservableCollection<DeviceViewModel> Devices { get; } = new();
        #endregion

        #region Constructor
        public ManualModuleViewModel(string name)
        {
            Name = name;
        }
        #endregion
    }

    // Manual 화면: 모듈을 고르고 장치를 하나씩 조작한다.
    // 조작 가능 여부와 막힌 이유는 화면이 정하지 않는다. 장비 쪽(모드 + 장치 Permissive)이 정한 것을 그대로 보여 준다
    public sealed class ManualViewModel : ObservableObject
    {
        #region Fields
        private readonly IClusterSession session;
        private readonly Action<CommandResult> report;
        private ManualModuleViewModel? selectedModule;
        private bool isManual;
        private double heaterTarget = 200;
        private int elevatorSlot = 1;
        #endregion

        #region Properties
        public ObservableCollection<ManualModuleViewModel> Modules { get; } = new();
        public ManualModuleViewModel? SelectedModule { get => selectedModule; set => SetProperty(ref selectedModule, value); }

        public bool IsManual { get => isManual; private set => SetProperty(ref isManual, value); }     // 모드 전환은 메인 창 상단바에 있다

        public double HeaterTarget { get => heaterTarget; set => SetProperty(ref heaterTarget, value); }   // 히터 On에 쓸 목표 온도
        public int ElevatorSlot { get => elevatorSlot; set => SetProperty(ref elevatorSlot, value); }      // Z축 "슬롯으로"에 쓸 슬롯 번호
        #endregion

        #region Constructor
        // report: 명령 결과를 알릴 곳 (메인 화면의 메시지 목록)
        public ManualViewModel(IClusterSession session, Action<CommandResult> report)
        {
            this.session = session;
            this.report = report;
        }
        #endregion

        #region Methods
        public void Apply(ClusterSnapshot snapshot)
        {
            IsManual = snapshot.Mode == OperationMode.Manual;

            List<ModuleSnapshot> modules = new() { snapshot.LoadLock.Module, snapshot.Transfer.Module };
            modules.AddRange(snapshot.Chambers.Select(chamber => chamber.Module));

            // 모듈과 장치 구성은 바뀌지 않는다. 처음 한 번만 만들고 그 뒤로는 값만 갱신한다
            if (Modules.Count == 0)
            {
                foreach (ModuleSnapshot module in modules)
                {
                    ManualModuleViewModel item = new ManualModuleViewModel(module.Name);
                    foreach (DeviceSnapshot device in module.Devices)
                        item.Devices.Add(new DeviceViewModel(device, Execute));
                    Modules.Add(item);
                }
                SelectedModule = Modules[0];
                return;
            }

            for (int i = 0; i < modules.Count; i++)
                for (int j = 0; j < modules[i].Devices.Count; j++)
                    Modules[i].Devices[j].Apply(modules[i].Devices[j]);
        }

        private void Execute(DeviceCommand command)
        {
            if (command.Action == DeviceAction.On)
                command = command with { Target = HeaterTarget };
            else if (command.Action == DeviceAction.MoveToSlot)
                command = command with { Target = ElevatorSlot };
            report(session.Execute(command));
        }
        #endregion
    }
}
