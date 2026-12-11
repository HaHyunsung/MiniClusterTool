using System;
using System.Collections.ObjectModel;
using System.Linq;

namespace FabStack.Cluster.App.ViewModels
{
    // 진행 현황의 한 줄: 무엇이(Lot, PM1), 어떤 레시피로, 몇 중 몇까지 왔고(글자와 막대), 시간이 얼마나 걸렸는지
    public sealed class RunLineViewModel : ObservableObject
    {
        #region Fields
        private string title = "";
        private string recipeText = "-";
        private string countText = "-";
        private double fraction;
        private string timeText = "-";
        #endregion

        #region Properties
        public string Title { get => title; private set => SetProperty(ref title, value); }                    // "Lot", "PM1"
        public string RecipeText { get => recipeText; private set => SetProperty(ref recipeText, value); }     // "ALD-Al2O3-200C v1". 없으면 "-"
        public string CountText { get => countText; private set => SetProperty(ref countText, value); }        // "웨이퍼 2 / 4", "스텝 3 / 8"
        public double Fraction { get => fraction; private set => SetProperty(ref fraction, value); }           // 막대 0~1
        public string TimeText { get => timeText; private set => SetProperty(ref timeText, value); }           // 걸린 시간 "12.3초", "1분 05초"
        #endregion

        #region Methods
        // 랏: 카세트로 돌아온 완료 웨이퍼 / 전체, 시작부터 걸린 시간
        public void Apply(LotSnapshot lot)
        {
            Title = "Lot";
            if (lot.State is not (LotState.Running or LotState.Completed))
            {
                Clear();
                return;
            }

            int wafers = lot.Slots.Count(slot => slot.HasWafer);
            int done = lot.Slots.Count(slot => slot.HasWafer && slot.Present && slot.State == WaferState.Processed);
            RecipeText = $"{lot.RecipeName} v{lot.RecipeVersion}";
            CountText = $"웨이퍼 {done} / {wafers}";
            Fraction = wafers == 0 ? 0 : (double)done / wafers;
            TimeText = lot.Elapsed is TimeSpan elapsed ? Duration(elapsed) : "-";
        }

        // 챔버: 돌고 있는(또는 방금 끝낸) Process 레시피의 스텝 번호 / 전체, 공정 시작부터 걸린 시간.
        // 막대는 끝난 스텝 수에 지금 스텝이 흐른 만큼을 더해 채운다
        public void Apply(ProcessChamberSnapshot chamber)
        {
            Title = chamber.Module.Name;
            ProcessProgress? progress = chamber.Progress;
            if (progress is null)
            {
                Clear();
                return;
            }

            ProcessRecipe recipe = progress.Recipe;
            int total = recipe.Steps.Count;
            bool finished = progress.Phase is ProcessPhase.Finishing or ProcessPhase.Done;
            int number = finished ? total : progress.StepNumber;        // 승온까지는 0

            double steps = finished ? total : Math.Max(0, number - 1);
            if (progress.Phase == ProcessPhase.Holding)
            {
                double seconds = recipe.Steps[number - 1].Duration.TotalSeconds;
                steps += seconds <= 0 ? 1 : Math.Clamp(progress.StepElapsed.TotalSeconds / seconds, 0, 1);
            }

            RecipeText = $"{recipe.Name} v{recipe.Version}";
            CountText = progress.Phase switch
            {
                ProcessPhase.Preparing or ProcessPhase.Ramping => $"스텝 0 / {total} (승온)",
                ProcessPhase.Done => $"스텝 {total} / {total} (완료)",
                _ => $"스텝 {number} / {total}"
            };
            Fraction = total == 0 ? 0 : steps / total;
            TimeText = Duration(progress.Elapsed);
        }

        private void Clear()
        {
            RecipeText = "-";
            CountText = "-";
            Fraction = 0;
            TimeText = "-";
        }

        // 걸린 시간. 1분 아래는 "12.3초", 그 위는 "1분 05초"
        public static string Duration(TimeSpan time)
        {
            if (time < TimeSpan.Zero) time = TimeSpan.Zero;
            return time.TotalSeconds < 60 ? $"{time.TotalSeconds:0.0}초" : $"{(int)time.TotalMinutes}분 {time.Seconds:00}초";
        }
        #endregion
    }

    // 진행 현황: 지금 도는 Lot 레시피 한 줄 + 챔버마다 Process 레시피 한 줄. Overview 오른쪽에 작게 보인다
    public sealed class ProgressViewModel : ObservableObject
    {
        #region Properties
        public RunLineViewModel Lot { get; } = new();
        public ObservableCollection<RunLineViewModel> Chambers { get; } = new();        // PM들
        #endregion

        #region Methods
        public void Apply(ClusterSnapshot snapshot)
        {
            Lot.Apply(snapshot.Lot);

            // 개수는 조립할 때 정해지고 바뀌지 않는다
            while (Chambers.Count < snapshot.Chambers.Count) Chambers.Add(new RunLineViewModel());
            for (int i = 0; i < snapshot.Chambers.Count; i++)
                Chambers[i].Apply(snapshot.Chambers[i]);
        }
        #endregion
    }
}
