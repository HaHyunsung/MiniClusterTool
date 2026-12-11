using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace FabStack.Cluster.App.ViewModels
{
    // 랏 진행 표의 한 줄 = 카세트 슬롯 하나. 그 웨이퍼가 지금 어디에 있고 어떤 상태인지
    public sealed class LotRunRowViewModel : ObservableObject
    {
        #region Fields
        private bool hasWafer;
        private bool isOut;
        private WaferState state;
        private string stateText = "";
        private string recipeText = "";
        private string chamberText = "";
        private string processedByText = "";
        private string locationText = "";
        #endregion

        #region Properties
        public int Number { get; }
        public bool HasWafer { get => hasWafer; private set => SetProperty(ref hasWafer, value); }         // false면 빈 슬롯
        public bool IsOut { get => isOut; private set => SetProperty(ref isOut, value); }                  // 장비 안에 나가 있다 (줄을 강조한다)
        public WaferState State { get => state; private set => SetProperty(ref state, value); }
        public string StateText { get => stateText; private set => SetProperty(ref stateText, value); }                    // "공정 전", "공정 중", "완료", "중단"
        public string RecipeText { get => recipeText; private set => SetProperty(ref recipeText, value); }                 // "ALD-Al2O3-200C v1"
        public string ChamberText { get => chamberText; private set => SetProperty(ref chamberText, value); }              // Lot 레시피에서 지정한 챔버. "자동", "PM1"
        public string ProcessedByText { get => processedByText; private set => SetProperty(ref processedByText, value); } // 실제로 공정한 챔버
        public string LocationText { get => locationText; private set => SetProperty(ref locationText, value); }           // "카세트", "PM1", "로봇"
        #endregion

        #region Constructor
        public LotRunRowViewModel(int number)
        {
            Number = number;
        }
        #endregion

        #region Methods
        // location: 웨이퍼가 카세트 밖에 있을 때 있는 곳
        public void Apply(SlotSnapshot slot, string location)
        {
            HasWafer = slot.HasWafer;
            IsOut = slot.HasWafer && !slot.Present;
            State = slot.State;
            StateText = slot.HasWafer ? SlotViewModel.StateText(slot.State) : "";
            RecipeText = slot.Recipe;
            ChamberText = slot.Chamber;
            ProcessedByText = slot.ProcessedBy;
            LocationText = !slot.HasWafer ? "" : slot.Present ? "카세트" : location;
        }
        #endregion
    }

    public enum StepRunStatus
    {
        Pending,        // 아직
        Current,        // 진행 중 (가스 전환 또는 유지)
        Done            // 끝남
    }

    // 공정 스텝 표의 한 줄 = Process 레시피의 스텝 하나
    public sealed class StepRunRowViewModel : ObservableObject
    {
        #region Fields
        private StepRunStatus status;
        private string statusText = "";
        private string elapsedText = "";
        #endregion

        #region Properties
        public int Number { get; }
        public string GasText { get; }                  // 여는 가스. "Gas1", "Gas1 + Gas3", 없으면 "-"
        public string SecondsText { get; }              // 설정 시간 "1.5"
        public double Seconds { get; }
        public StepRunStatus Status
        {
            get => status;
            private set
            {
                if (!SetProperty(ref status, value)) return;
                OnPropertyChanged(nameof(IsCurrent));
                OnPropertyChanged(nameof(IsDone));
            }
        }

        public bool IsCurrent => status == StepRunStatus.Current;      // 줄을 강조한다
        public bool IsDone => status == StepRunStatus.Done;            // 글자를 흐리게 한다
        public string StatusText { get => statusText; private set => SetProperty(ref statusText, value); }      // "진행", "완료", ""
        public string ElapsedText { get => elapsedText; private set => SetProperty(ref elapsedText, value); }   // 흐른 유지 시간 "0.6". 아직이면 ""
        #endregion

        #region Constructor
        public StepRunRowViewModel(int number, ProcessStep step)
        {
            Number = number;
            Seconds = step.Duration.TotalSeconds;
            SecondsText = $"{Seconds:0.0}";

            List<string> open = new();
            for (int i = 0; i < step.GasOpen.Count; i++)
                if (step.GasOpen[i]) open.Add($"Gas{i + 1}");
            GasText = open.Count == 0 ? "-" : string.Join(" + ", open);
        }
        #endregion

        #region Methods
        // elapsed: 이 스텝의 유지 시간이 흐른 만큼(초). 진행 중인 스텝에만 의미가 있다
        public void Apply(StepRunStatus newStatus, double elapsed)
        {
            Status = newStatus;
            StatusText = newStatus switch
            {
                StepRunStatus.Current => "진행",
                StepRunStatus.Done => "완료",
                _ => ""
            };
            ElapsedText = newStatus switch
            {
                StepRunStatus.Current => $"{Math.Min(elapsed, Seconds):0.0}",
                StepRunStatus.Done => SecondsText,
                _ => ""
            };
        }
        #endregion
    }

    // 챔버 하나의 공정 진행: 어떤 웨이퍼를 어떤 레시피로 돌리고 있고, 지금 몇 번째 스텝이며 시간이 얼마나 흘렀는지.
    // 공정이 끝나면 다음 공정이 시작될 때까지 끝난 모습(전부 완료)으로 남는다
    public sealed class ChamberRunViewModel : ObservableObject
    {
        #region Fields
        private string name = "";
        private string statusText = "";
        private bool isProcessing;
        private string waferText = "-";
        private string recipeText = "-";
        private string temperatureText = "-";
        private string phaseText = "-";
        private string stepTimeText = "-";
        private double stepFraction;
        private string elapsedText = "-";
        private string remainingText = "-";
        private ProcessRecipe? shown;           // Steps를 만든 레시피. 바뀌면 다시 만든다
        #endregion

        #region Properties
        public string Name { get => name; private set => SetProperty(ref name, value); }
        public string StatusText { get => statusText; private set => SetProperty(ref statusText, value); }                 // "공정 중", "완료", "공정 없음"
        public bool IsProcessing { get => isProcessing; private set => SetProperty(ref isProcessing, value); }
        public string WaferText { get => waferText; private set => SetProperty(ref waferText, value); }                    // "W3"
        public string RecipeText { get => recipeText; private set => SetProperty(ref recipeText, value); }                 // "ALD-Al2O3-200C v1"
        public string TemperatureText { get => temperatureText; private set => SetProperty(ref temperatureText, value); } // 현재 / 레시피 설정 "198.5 / 200 ℃"
        public string PhaseText { get => phaseText; private set => SetProperty(ref phaseText, value); }                    // "승온", "스텝 3 / 8 유지"
        public string StepTimeText { get => stepTimeText; private set => SetProperty(ref stepTimeText, value); }           // 현재 스텝의 경과 / 설정 "0.6 / 1.0 초"
        public double StepFraction { get => stepFraction; private set => SetProperty(ref stepFraction, value); }           // 현재 스텝이 흐른 비율 0~1 (막대)
        public string ElapsedText { get => elapsedText; private set => SetProperty(ref elapsedText, value); }              // 공정 시작부터 "12.3초"
        public string RemainingText { get => remainingText; private set => SetProperty(ref remainingText, value); }        // 남은 스텝 유지 시간의 합 "6.4초"
        public ObservableCollection<StepRunRowViewModel> Steps { get; } = new();
        #endregion

        #region Methods
        public void Apply(ProcessChamberSnapshot snapshot)
        {
            Name = snapshot.Module.Name;

            ProcessProgress? progress = snapshot.Progress;
            if (progress is null)
            {
                Clear();
                return;
            }

            ProcessRecipe recipe = progress.Recipe;
            if (!ReferenceEquals(shown, recipe))
            {
                Steps.Clear();
                for (int i = 0; i < recipe.Steps.Count; i++)
                    Steps.Add(new StepRunRowViewModel(i + 1, recipe.Steps[i]));
                shown = recipe;
            }

            bool done = progress.Phase == ProcessPhase.Done;
            bool inStep = progress.Phase is ProcessPhase.GasSwitching or ProcessPhase.Holding;
            double stepElapsed = progress.StepElapsed.TotalSeconds;

            double remaining = 0;
            foreach (StepRunRowViewModel row in Steps)
            {
                StepRunStatus status = row.Number < progress.StepNumber || (row.Number == progress.StepNumber && !inStep) ? StepRunStatus.Done
                                     : row.Number == progress.StepNumber ? StepRunStatus.Current
                                     : StepRunStatus.Pending;
                row.Apply(status, stepElapsed);
                remaining += status switch
                {
                    StepRunStatus.Pending => row.Seconds,
                    StepRunStatus.Current => Math.Max(0, row.Seconds - stepElapsed),
                    _ => 0
                };
            }

            IsProcessing = !done;
            StatusText = done ? "완료" : "공정 중";
            WaferText = progress.WaferId is int id ? $"W{id}" : "-";
            RecipeText = $"{recipe.Name} v{recipe.Version}";
            TemperatureText = $"{snapshot.Temperature:0.0} / {recipe.Temperature:0.#} ℃";
            PhaseText = progress.Phase switch
            {
                ProcessPhase.Preparing => "게이트 닫기",
                ProcessPhase.Ramping => "승온",
                ProcessPhase.GasSwitching => $"스텝 {progress.StepNumber} / {recipe.Steps.Count} 가스 전환",
                ProcessPhase.Holding => $"스텝 {progress.StepNumber} / {recipe.Steps.Count} 유지",
                ProcessPhase.Finishing => "가스 닫기",
                _ => "완료"
            };

            StepRunRowViewModel? current = progress.Phase == ProcessPhase.Holding ? Steps.FirstOrDefault(row => row.Number == progress.StepNumber) : null;
            StepTimeText = current is null ? "-" : $"{Math.Min(stepElapsed, current.Seconds):0.0} / {current.SecondsText} 초";
            StepFraction = current is null || current.Seconds <= 0 ? 0 : Math.Clamp(stepElapsed / current.Seconds, 0, 1);
            ElapsedText = ProgressViewModel.Duration(progress.Elapsed);
            RemainingText = done ? "-" : ProgressViewModel.Duration(TimeSpan.FromSeconds(remaining));
        }

        private void Clear()
        {
            if (shown is not null)
            {
                Steps.Clear();
                shown = null;
            }
            IsProcessing = false;
            StatusText = "공정 없음";
            WaferText = "-";
            RecipeText = "-";
            TemperatureText = "-";
            PhaseText = "-";
            StepTimeText = "-";
            StepFraction = 0;
            ElapsedText = "-";
            RemainingText = "-";
        }
        #endregion
    }

    // 공정 진행 화면: 왼쪽에 랏(카세트)의 슬롯별 진행, 오른쪽에 챔버마다 돌고 있는 Process 레시피의 스텝과 시간.
    // 레시피 화면이 "무엇을 할지"를 고치는 곳이라면 여기는 "지금 어디까지 했는지"를 보는 곳이다
    public sealed class ProgressViewModel : ObservableObject
    {
        #region Fields
        private string lotIdText = "-";
        private string lotStateText = "";
        private string lotRecipeText = "-";
        private string startedText = "-";
        private string elapsedText = "-";
        private string progressText = "-";
        #endregion

        #region Properties
        public string LotIdText { get => lotIdText; private set => SetProperty(ref lotIdText, value); }                // 카세트가 없으면 "-"
        public string LotStateText { get => lotStateText; private set => SetProperty(ref lotStateText, value); }       // "투입 대기", "진행 중" 등
        public string LotRecipeText { get => lotRecipeText; private set => SetProperty(ref lotRecipeText, value); }    // "ALD-Al2O3-4W v1"
        public string StartedText { get => startedText; private set => SetProperty(ref startedText, value); }          // 시작 시각 "21:07:15"
        public string ElapsedText { get => elapsedText; private set => SetProperty(ref elapsedText, value); }          // 시작부터 "1분 05초"
        public string ProgressText { get => progressText; private set => SetProperty(ref progressText, value); }       // "완료 2 / 4"
        public ObservableCollection<LotRunRowViewModel> Slots { get; } = new();             // 1번 슬롯부터
        public ObservableCollection<ChamberRunViewModel> Chambers { get; } = new();         // PM들
        #endregion

        #region Methods
        public void Apply(ClusterSnapshot snapshot)
        {
            LotSnapshot lot = snapshot.Lot;
            bool started = lot.State is LotState.Running or LotState.Completed;
            int wafers = lot.Slots.Count(slot => slot.HasWafer);
            int done = lot.Slots.Count(slot => slot.HasWafer && slot.Present && slot.State == WaferState.Processed);

            LotIdText = lot.State == LotState.None ? "-" : lot.LotId;
            LotStateText = lot.State switch
            {
                LotState.Loaded => "시작 대기",
                LotState.Running => lot.Recovering ? "회수 중" : "진행 중",
                LotState.Completed => "배출 대기",
                _ => "투입 대기"
            };
            LotRecipeText = started ? $"{lot.RecipeName} v{lot.RecipeVersion}" : "-";
            StartedText = lot.StartedAt is DateTimeOffset at ? at.ToLocalTime().ToString("HH:mm:ss") : "-";
            ElapsedText = lot.Elapsed is TimeSpan elapsed ? Duration(elapsed) : "-";
            ProgressText = started ? $"완료 {done} / {wafers}" : "-";

            if (Slots.Count != lot.Slots.Count)
            {
                Slots.Clear();
                foreach (SlotSnapshot slot in lot.Slots)
                    Slots.Add(new LotRunRowViewModel(slot.Number));
            }
            for (int i = 0; i < Slots.Count; i++)
                Slots[i].Apply(lot.Slots[i], LocationOf(snapshot, lot.Slots[i].Number));

            // 개수는 조립할 때 정해지고 바뀌지 않는다
            while (Chambers.Count < snapshot.Chambers.Count) Chambers.Add(new ChamberRunViewModel());
            for (int i = 0; i < snapshot.Chambers.Count; i++)
                Chambers[i].Apply(snapshot.Chambers[i]);
        }

        // 카세트 밖에 나가 있는 웨이퍼가 있는 곳. 웨이퍼 번호는 슬롯 번호와 같다
        private static string LocationOf(ClusterSnapshot snapshot, int waferId)
        {
            foreach (ProcessChamberSnapshot chamber in snapshot.Chambers)
                if (chamber.Module.WaferId == waferId) return chamber.Module.Name;

            return snapshot.Transfer.Module.WaferId == waferId ? "로봇" : "이송 중";
        }

        // 걸린 시간. 1분 아래는 "12.3초", 그 위는 "1분 05초"
        public static string Duration(TimeSpan time)
        {
            if (time < TimeSpan.Zero) time = TimeSpan.Zero;
            return time.TotalSeconds < 60 ? $"{time.TotalSeconds:0.0}초" : $"{(int)time.TotalMinutes}분 {time.Seconds:00}초";
        }
        #endregion
    }
}
