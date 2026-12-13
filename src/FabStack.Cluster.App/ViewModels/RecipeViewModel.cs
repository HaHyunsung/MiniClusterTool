using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace FabStack.Cluster.App.ViewModels
{
    // Process 레시피의 가스 밸브 한 개
    public sealed class GasItemViewModel : ObservableObject
    {
        #region Fields
        private bool isOpen;
        #endregion

        #region Properties
        public string Name { get; }
        public bool IsOpen { get => isOpen; set => SetProperty(ref isOpen, value); }
        #endregion

        #region Constructor
        public GasItemViewModel(string name)
        {
            Name = name;
        }
        #endregion
    }

    // Process 레시피의 스텝 한 줄: 유지 시간 + 가스 밸브별 열림. 줄을 지우거나 위아래로 옮기는 버튼도 줄이 가진다
    public sealed class ProcessStepRowViewModel : ObservableObject
    {
        #region Fields
        private int number;
        private double seconds;
        #endregion

        #region Properties
        public int Number { get => number; set => SetProperty(ref number, value); }         // 1부터. 순서가 바뀌면 다시 매긴다
        public double Seconds { get => seconds; set => SetProperty(ref seconds, value); }
        public ObservableCollection<GasItemViewModel> Gases { get; } = new();
        public RelayCommand MoveUpCommand { get; }
        public RelayCommand MoveDownCommand { get; }
        public RelayCommand RemoveCommand { get; }
        #endregion

        #region Constructor
        // move: (이 줄, -1 위로 / +1 아래로), remove: 이 줄 지우기. 목록을 가진 RecipeViewModel이 처리한다
        public ProcessStepRowViewModel(double seconds, IReadOnlyList<string> gasNames, IReadOnlyList<bool> gasOpen,
                                       Action<ProcessStepRowViewModel, int> move, Action<ProcessStepRowViewModel> remove)
        {
            this.seconds = seconds;
            for (int i = 0; i < gasNames.Count; i++)
                Gases.Add(new GasItemViewModel(gasNames[i]) { IsOpen = i < gasOpen.Count && gasOpen[i] });

            MoveUpCommand = new RelayCommand(() => move(this, -1));
            MoveDownCommand = new RelayCommand(() => move(this, +1));
            RemoveCommand = new RelayCommand(() => remove(this));
        }
        #endregion
    }

    // Lot 레시피의 슬롯 한 줄: 웨이퍼 유무, Process 레시피, 챔버.
    // 고를 수 있는 값 목록(ProcessChoices, ChamberChoices)도 줄마다 들고 있어서, 화면의 콤보 상자가 줄 하나만 보고 그릴 수 있다
    public sealed class LotSlotRowViewModel : ObservableObject
    {
        #region Fields
        private bool hasWafer;
        private string? processRecipe;
        private string chamber = RecipeViewModel.AutoChamber;
        #endregion

        #region Properties
        public int Number { get; }
        public ObservableCollection<string> ProcessChoices { get; }
        public ObservableCollection<string> ChamberChoices { get; }

        // 웨이퍼를 넣으면 레시피는 목록의 첫 번째, 챔버는 자동에서 시작한다(빈 칸으로 저장하려다 검증에 걸리는 일을 줄인다).
        // 웨이퍼를 빼면 고른 값을 지운다: 꺼진 칸에 예전 값이 남아 보이지 않고, 다시 넣었을 때 예전 값이 되살아나지 않는다
        public bool HasWafer
        {
            get => hasWafer;
            set
            {
                if (!SetProperty(ref hasWafer, value)) return;

                if (value)
                {
                    ProcessRecipe ??= ProcessChoices.FirstOrDefault();
                }
                else
                {
                    ProcessRecipe = null;
                    chamber = RecipeViewModel.AutoChamber;
                }
                OnPropertyChanged(nameof(Chamber));
            }
        }

        public string? ProcessRecipe { get => processRecipe; set => SetProperty(ref processRecipe, value); }

        // 웨이퍼가 없는 슬롯은 null(콤보 상자가 빈 칸으로 보인다). 화면이 빈 값을 되돌려 써도 무시한다
        public string? Chamber
        {
            get => hasWafer ? chamber : null;
            set
            {
                if (value is not null) SetProperty(ref chamber, value);
            }
        }
        #endregion

        #region Constructor
        public LotSlotRowViewModel(int number, ObservableCollection<string> processChoices, ObservableCollection<string> chamberChoices)
        {
            Number = number;
            ProcessChoices = processChoices;
            ChamberChoices = chamberChoices;
        }
        #endregion
    }

    // 레시피 화면: Process 레시피와 Lot 레시피를 고르고, 고치고, 검증해서 새 버전으로 저장한다.
    //
    // 저장 규칙
    // - 저장은 항상 새 버전 추가다. 이미 저장된 버전은 바뀌지 않으므로, 지난 처리 이력이 가리키는 조건은 그대로 남는다.
    // - 검증(RecipeRules)에 걸리면 저장하지 않고 이유를 보여 준다. 랏을 시작할 때도 같은 규칙으로 다시 검증한다.
    // - 진행 중인 랏은 시작할 때의 버전으로 끝까지 돈다. 새 버전은 다음 랏부터 쓰인다.
    //
    // 삭제 규칙
    // - 목록에서 고른(저장된) 레시피를 지운다. 누르면 한 번 더 묻는다.
    // - Lot 레시피의 최신 버전이 쓰고 있는 Process 레시피, 시작해서 아직 배출하지 않은 랏이 쓰는 레시피는 지울 수 없다.
    // - 지운 레시피는 목록에서 사라지고 새 랏에 쓸 수 없다. 이력이 가리키는 버전 기록은 저장소가 남겨 둔다(IRecipeRepository 설명 참고).
    // DB는 화면을 열 때와 저장할 때만 읽고 쓴다(작은 조회라 화면 스레드에서 바로 한다)
    public sealed class RecipeViewModel : ObservableObject
    {
        #region Fields
        public const string AutoChamber = "자동";

        private readonly IRecipeRepository recipes;
        private readonly ILotRecipeRepository lotRecipes;
        private readonly ToolLayout layout;
        private readonly Action? onSaved;
        private readonly IUserPrompt? prompt;
        private readonly Func<LotSnapshot?>? currentLot;

        private string? selectedProcess;
        private string processName = "";
        private double temperature;
        private double rampTimeoutSeconds;
        private string processTotalText = "";
        private string processVersionText = "";
        private string processMessage = "";
        private bool processHasError;

        private string? selectedLot;
        private string lotName = "";
        private string lotVersionText = "";
        private string lotMessage = "";
        private bool lotHasError;
        private string? bulkProcess;
        private string bulkChamber = AutoChamber;
        #endregion

        #region Properties
        // Process 레시피
        public ObservableCollection<string> ProcessNames { get; } = new();

        public string? SelectedProcess
        {
            get => selectedProcess;
            set
            {
                if (!SetProperty(ref selectedProcess, value)) return;

                DeleteProcessCommand.RaiseCanExecuteChanged();
                if (value is not null) ShowProcess(recipes.GetLatest(value));
            }
        }

        public string ProcessName { get => processName; set => SetProperty(ref processName, value); }
        public double Temperature { get => temperature; set => SetProperty(ref temperature, value); }
        public double RampTimeoutSeconds { get => rampTimeoutSeconds; set => SetProperty(ref rampTimeoutSeconds, value); }
        public IReadOnlyList<string> GasNames { get; }                                      // 스텝 표의 가스 열 이름
        public ObservableCollection<ProcessStepRowViewModel> ProcessSteps { get; } = new(); // 스텝 표. 위에서 아래로 실행된다
        public string ProcessTotalText { get => processTotalText; private set => SetProperty(ref processTotalText, value); }    // "4스텝 · 합 8초"
        public string ProcessVersionText { get => processVersionText; private set => SetProperty(ref processVersionText, value); }
        public ObservableCollection<string> ProcessVersions { get; } = new();       // 버전 이력 (최신부터)
        public string ProcessMessage { get => processMessage; private set => SetProperty(ref processMessage, value); }
        public bool ProcessHasError { get => processHasError; private set => SetProperty(ref processHasError, value); }

        // Lot 레시피
        public ObservableCollection<string> LotNames { get; } = new();

        public string? SelectedLot
        {
            get => selectedLot;
            set
            {
                if (!SetProperty(ref selectedLot, value)) return;

                DeleteLotCommand.RaiseCanExecuteChanged();
                if (value is not null) ShowLot(lotRecipes.GetLatest(value));
            }
        }

        public string LotName { get => lotName; set => SetProperty(ref lotName, value); }
        public ObservableCollection<LotSlotRowViewModel> LotSlots { get; } = new();     // 슬롯 수만큼, 1번부터
        public ObservableCollection<string> ChamberChoices { get; } = new();            // "자동" + 챔버 이름
        public string? BulkProcess { get => bulkProcess; set => SetProperty(ref bulkProcess, value); }       // 일괄 적용할 값
        public string BulkChamber { get => bulkChamber; set => SetProperty(ref bulkChamber, value ?? AutoChamber); }
        public string LotVersionText { get => lotVersionText; private set => SetProperty(ref lotVersionText, value); }
        public ObservableCollection<string> LotVersions { get; } = new();
        public string LotMessage { get => lotMessage; private set => SetProperty(ref lotMessage, value); }
        public bool LotHasError { get => lotHasError; private set => SetProperty(ref lotHasError, value); }

        public RelayCommand NewProcessCommand { get; }
        public RelayCommand AddStepCommand { get; }         // 맨 아래에 스텝 추가 (마지막 스텝의 시간을 물려받고 가스는 전부 닫힘)
        public RelayCommand SaveProcessCommand { get; }
        public RelayCommand DeleteProcessCommand { get; }   // 목록에서 고른 레시피 삭제. 고른 것이 없으면 꺼진다
        public RelayCommand NewLotCommand { get; }
        public RelayCommand FillAllCommand { get; }         // 모든 슬롯에 웨이퍼 + 일괄 값
        public RelayCommand ClearAllCommand { get; }        // 모든 슬롯 비우기
        public RelayCommand CheckLotCommand { get; }        // 저장하지 않고 검증만
        public RelayCommand SaveLotCommand { get; }
        public RelayCommand DeleteLotCommand { get; }
        #endregion

        #region Constructor
        // onSaved: 저장하거나 삭제할 때마다 불린다(상단의 Lot 레시피 목록을 다시 읽게 하려고)
        // prompt: 삭제 전에 묻는 창구. 없으면 묻지 않고 지운다
        // currentLot: 지금 장비에 있는 랏. 그 랏이 쓰는 레시피는 지우지 못하게 하려고 받는다. 없으면 보지 않는다
        public RecipeViewModel(IRecipeRepository recipes, ILotRecipeRepository lotRecipes, ToolLayout layout, Action? onSaved = null,
                               IUserPrompt? prompt = null, Func<LotSnapshot?>? currentLot = null)
        {
            this.recipes = recipes;
            this.lotRecipes = lotRecipes;
            this.layout = layout;
            this.onSaved = onSaved;
            this.prompt = prompt;
            this.currentLot = currentLot;

            int gasCount = layout.Chambers.Count == 0 ? 0 : layout.Chambers.Max(chamber => chamber.GasCount);
            GasNames = Enumerable.Range(1, gasCount).Select(i => $"Gas{i}").ToList();

            ChamberChoices.Add(AutoChamber);
            foreach (ChamberLayout chamber in layout.Chambers)
                ChamberChoices.Add(chamber.Name);

            for (int number = 1; number <= layout.SlotCount; number++)
                LotSlots.Add(new LotSlotRowViewModel(number, ProcessNames, ChamberChoices));

            NewProcessCommand = new RelayCommand(NewProcess);
            AddStepCommand = new RelayCommand(() => AddStep(ProcessSteps.LastOrDefault()?.Seconds ?? 2, Array.Empty<bool>()));
            SaveProcessCommand = new RelayCommand(SaveProcess);
            DeleteProcessCommand = new RelayCommand(DeleteProcess, () => SelectedProcess is not null);
            NewLotCommand = new RelayCommand(NewLot);
            FillAllCommand = new RelayCommand(FillAll);
            ClearAllCommand = new RelayCommand(ClearAll);
            CheckLotCommand = new RelayCommand(() => CheckLot());
            SaveLotCommand = new RelayCommand(SaveLot);
            DeleteLotCommand = new RelayCommand(DeleteLot, () => SelectedLot is not null);

            NewProcess();
            NewLot();
        }
        #endregion

        #region Methods
        // 화면을 열 때. 이름 목록을 DB에서 다시 읽고, 고른 것이 없으면 첫 번째를 보여 준다
        public void Reload()
        {
            Replace(ProcessNames, recipes.GetNames());
            Replace(LotNames, lotRecipes.GetNames());

            if (SelectedProcess is null || !ProcessNames.Contains(SelectedProcess)) SelectedProcess = ProcessNames.FirstOrDefault();
            if (SelectedLot is null || !LotNames.Contains(SelectedLot)) SelectedLot = LotNames.FirstOrDefault();
            if (BulkProcess is null || !ProcessNames.Contains(BulkProcess)) BulkProcess = ProcessNames.FirstOrDefault();
        }

        // 목록을 새 내용에 맞춘다. 통째로 비웠다 채우지 않고 달라진 것만 빼고 넣는다:
        // 비우는 순간 이 목록에 묶인 콤보 상자들이 고른 값을 잃기 때문이다
        public static void Replace(ObservableCollection<string> target, IReadOnlyList<string> items)
        {
            for (int i = target.Count - 1; i >= 0; i--)
                if (!items.Contains(target[i])) target.RemoveAt(i);

            for (int i = 0; i < items.Count; i++)
            {
                if (i < target.Count && target[i] == items[i]) continue;

                int at = target.IndexOf(items[i]);
                if (at >= 0) target.Move(at, i);
                else target.Insert(i, items[i]);
            }
        }

        // ---- Process 레시피 ----

        private void NewProcess()
        {
            selectedProcess = null;
            OnPropertyChanged(nameof(SelectedProcess));
            DeleteProcessCommand.RaiseCanExecuteChanged();

            ProcessName = "";
            Temperature = 200;
            RampTimeoutSeconds = 15;
            ProcessSteps.Clear();
            AddStep(2, Array.Empty<bool>());
            ProcessVersions.Clear();
            ProcessVersionText = "새 레시피";
            SetProcessMessage("", error: false);
        }

        private void ShowProcess(ProcessRecipe? recipe)
        {
            if (recipe is null) return;

            ProcessName = recipe.Name;
            Temperature = recipe.Temperature;
            RampTimeoutSeconds = recipe.RampTimeout.TotalSeconds;
            ProcessSteps.Clear();
            foreach (ProcessStep step in recipe.Steps)
                AddStep(step.Duration.TotalSeconds, step.GasOpen);

            ProcessVersions.Clear();
            foreach (ProcessRecipe version in recipes.GetVersions(recipe.Name).Reverse())
                ProcessVersions.Add(Describe(version));
            ProcessVersionText = $"저장된 최신 v{recipe.Version}";
            SetProcessMessage("", error: false);
        }

        // ---- 스텝 표 ----

        private void AddStep(double seconds, IReadOnlyList<bool> gasOpen)
        {
            ProcessStepRowViewModel row = new(seconds, GasNames, gasOpen, MoveStep, RemoveStep);
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(ProcessStepRowViewModel.Seconds)) UpdateStepSummary();
            };
            ProcessSteps.Add(row);
            UpdateStepSummary();
        }

        private void MoveStep(ProcessStepRowViewModel row, int direction)
        {
            int from = ProcessSteps.IndexOf(row);
            int to = from + direction;
            if (from < 0 || to < 0 || to >= ProcessSteps.Count) return;

            ProcessSteps.Move(from, to);
            UpdateStepSummary();
        }

        private void RemoveStep(ProcessStepRowViewModel row)
        {
            ProcessSteps.Remove(row);
            UpdateStepSummary();
        }

        // 스텝 번호를 위에서부터 다시 매기고 합계를 고친다
        private void UpdateStepSummary()
        {
            for (int i = 0; i < ProcessSteps.Count; i++)
                ProcessSteps[i].Number = i + 1;

            double total = ProcessSteps.Sum(step => double.IsNaN(step.Seconds) ? 0 : step.Seconds);
            ProcessTotalText = $"{ProcessSteps.Count}스텝 · 합 {total:0.#}초";
        }

        public static string Describe(ProcessRecipe recipe) =>
            $"v{recipe.Version}   {recipe.Temperature:0.#} ℃   {recipe.StepsText}   승온 제한 {recipe.RampTimeout.TotalSeconds:0.#}초";

        // 이력에 남기는 공정 조건 한 줄: "200 ℃ · O-- 2초 → --O 2초"
        public static string Condition(ProcessRecipe recipe) => $"{recipe.Temperature:0.#} ℃ · {recipe.StepsText}";

        private ProcessRecipe EditedProcess() =>
            new ProcessRecipe(ProcessName.Trim(), Temperature,
                              ProcessSteps.Select(step => new ProcessStep(step.Gases.Select(gas => gas.IsOpen).ToList(), ToTime(step.Seconds))).ToList(),
                              ToTime(RampTimeoutSeconds));

        // 숫자 칸이 비정상이어도(NaN, 너무 큰 값) 예외 없이 검증에서 걸리게 한다
        private static TimeSpan ToTime(double seconds) =>
            double.IsNaN(seconds) || seconds < 0 || seconds > 86400 ? TimeSpan.Zero : TimeSpan.FromSeconds(seconds);

        private void SaveProcess()
        {
            ProcessRecipe edited = EditedProcess();

            IReadOnlyList<string> errors = RecipeRules.Validate(edited, layout);
            if (errors.Count > 0)
            {
                SetProcessMessage("저장 안 됨: " + string.Join(" / ", errors), error: true);
                return;
            }

            ProcessRecipe? latest = recipes.GetLatest(edited.Name);
            if (latest is not null && latest.SameConditions(edited))
            {
                SetProcessMessage($"바뀐 내용이 없습니다 (v{latest.Version}과 같음)", error: false);
                return;
            }

            ProcessRecipe saved = recipes.SaveNewVersion(edited);
            Reload();
            selectedProcess = null;                 // 같은 이름이어도 새 버전을 다시 보여 주도록
            SelectedProcess = saved.Name;
            SetProcessMessage($"저장: {saved.Name} v{saved.Version}. 다음에 시작하는 랏부터 쓰입니다", error: false);
            onSaved?.Invoke();
        }

        private void DeleteProcess()
        {
            string? name = SelectedProcess;
            if (name is null) return;

            IReadOnlyList<string> users = lotRecipes.GetNamesUsing(name);
            if (users.Count > 0)
            {
                SetProcessMessage($"삭제 안 됨: Lot 레시피 {string.Join(", ", users)}에서 사용 중", error: true);
                return;
            }
            if (StartedLotRecipe() is LotRecipe started && started.Slots.Any(slot => slot.ProcessRecipe == name))
            {
                SetProcessMessage("삭제 안 됨: 진행 중인 랏이 사용 중. 랏을 배출한 뒤에 삭제할 수 있습니다", error: true);
                return;
            }
            if (prompt is not null && !prompt.Confirm("Process 레시피 삭제", DeleteQuestion("Process", name))) return;

            RecipeDeleteResult result = recipes.Delete(name);
            Reload();
            if (SelectedProcess is null) NewProcess();
            SetProcessMessage(DeleteMessage(name, result), error: result == RecipeDeleteResult.NotFound);
            onSaved?.Invoke();
        }

        // 시작해서 아직 배출하지 않은 랏의 Lot 레시피(시작할 때 고정된 버전). 그런 랏이 없으면 null
        private LotRecipe? StartedLotRecipe()
        {
            LotSnapshot? lot = currentLot?.Invoke();
            if (lot is null || lot.State == LotState.None || lot.RecipeName.Length == 0) return null;

            return lotRecipes.Get(lot.RecipeName, lot.RecipeVersion);
        }

        private static string DeleteQuestion(string kind, string name) =>
            $"삭제할 {kind} 레시피: {name}\n\n목록에서 사라지고 새 랏에 쓸 수 없게 됩니다.\n지난 이력에 남은 기록은 그대로 조회됩니다. 계속할까요?";

        private static string DeleteMessage(string name, RecipeDeleteResult result) => result switch
        {
            RecipeDeleteResult.Removed => $"삭제: {name}",
            RecipeDeleteResult.Hidden => $"삭제: {name}. 이력이 참조하는 버전 기록은 보존됩니다",
            _ => $"삭제 안 됨: 이미 없는 레시피 ({name})"
        };

        private void SetProcessMessage(string message, bool error)
        {
            ProcessMessage = message;
            ProcessHasError = error;
        }

        // ---- Lot 레시피 ----

        private void NewLot()
        {
            selectedLot = null;
            OnPropertyChanged(nameof(SelectedLot));
            DeleteLotCommand.RaiseCanExecuteChanged();

            LotName = "";
            foreach (LotSlotRowViewModel row in LotSlots)
            {
                row.HasWafer = false;
                row.ProcessRecipe = null;
                row.Chamber = AutoChamber;
            }
            LotVersions.Clear();
            LotVersionText = "새 레시피";
            SetLotMessage("", error: false);
        }

        private void ShowLot(LotRecipe? recipe)
        {
            if (recipe is null) return;

            LotName = recipe.Name;
            Dictionary<int, LotSlot> bySlot = recipe.Slots.ToDictionary(slot => slot.Slot);
            foreach (LotSlotRowViewModel row in LotSlots)
            {
                bool found = bySlot.TryGetValue(row.Number, out LotSlot? slot);
                row.HasWafer = found;
                row.ProcessRecipe = found ? slot!.ProcessRecipe : null;
                row.Chamber = found ? slot!.Chamber ?? AutoChamber : AutoChamber;
            }

            LotVersions.Clear();
            foreach (LotRecipe version in lotRecipes.GetVersions(recipe.Name).Reverse())
                LotVersions.Add(Describe(version));
            LotVersionText = $"저장된 최신 v{recipe.Version}";
            SetLotMessage("", error: false);
        }

        // "v2   웨이퍼 10매   Demo 10   자동 8, PM1 2"
        public static string Describe(LotRecipe recipe)
        {
            string byProcess = string.Join(", ", recipe.Slots.GroupBy(slot => slot.ProcessRecipe).Select(group => $"{group.Key} {group.Count()}"));
            string byChamber = string.Join(", ", recipe.Slots.GroupBy(slot => slot.Chamber ?? AutoChamber).Select(group => $"{group.Key} {group.Count()}"));
            return $"v{recipe.Version}   웨이퍼 {recipe.Slots.Count}매   {byProcess}   {byChamber}";
        }

        private void FillAll()
        {
            foreach (LotSlotRowViewModel row in LotSlots)
            {
                row.HasWafer = true;
                row.ProcessRecipe = BulkProcess;
                row.Chamber = BulkChamber;
            }
        }

        private void ClearAll()
        {
            foreach (LotSlotRowViewModel row in LotSlots)
                row.HasWafer = false;
        }

        private LotRecipe EditedLot() =>
            new LotRecipe(LotName.Trim(),
                          LotSlots.Where(row => row.HasWafer)
                                  .Select(row => new LotSlot(row.Number, row.ProcessRecipe ?? "", row.Chamber == AutoChamber ? null : row.Chamber))
                                  .ToList());

        // 검증 결과를 메시지에 쓰고, 통과했으면 true
        private bool CheckLot()
        {
            IReadOnlyList<string> errors = RecipeRules.Validate(EditedLot(), recipes.GetLatest, layout);
            if (errors.Count > 0)
            {
                SetLotMessage("검증 실패: " + string.Join(" / ", errors), error: true);
                return false;
            }

            SetLotMessage($"검증 통과: 웨이퍼 {LotSlots.Count(row => row.HasWafer)}매", error: false);
            return true;
        }

        private void SaveLot()
        {
            if (!CheckLot()) return;

            LotRecipe edited = EditedLot();
            LotRecipe? latest = lotRecipes.GetLatest(edited.Name);
            if (latest is not null && latest.Slots.SequenceEqual(edited.Slots))
            {
                SetLotMessage($"바뀐 내용이 없습니다 (v{latest.Version}과 같음)", error: false);
                return;
            }

            LotRecipe saved = lotRecipes.SaveNewVersion(edited);
            Reload();
            selectedLot = null;
            SelectedLot = saved.Name;
            SetLotMessage($"저장: {saved.Name} v{saved.Version}. 다음에 시작하는 랏부터 쓰입니다", error: false);
            onSaved?.Invoke();
        }

        private void DeleteLot()
        {
            string? name = SelectedLot;
            if (name is null) return;

            LotSnapshot? lot = currentLot?.Invoke();
            if (lot is not null && lot.State != LotState.None && lot.RecipeName == name)
            {
                SetLotMessage("삭제 안 됨: 진행 중인 랏이 사용 중. 랏을 배출한 뒤에 삭제할 수 있습니다", error: true);
                return;
            }
            if (prompt is not null && !prompt.Confirm("Lot 레시피 삭제", DeleteQuestion("Lot", name))) return;

            RecipeDeleteResult result = lotRecipes.Delete(name);
            Reload();
            if (SelectedLot is null) NewLot();
            SetLotMessage(DeleteMessage(name, result), error: result == RecipeDeleteResult.NotFound);
            onSaved?.Invoke();
        }

        private void SetLotMessage(string message, bool error)
        {
            LotMessage = message;
            LotHasError = error;
        }
        #endregion
    }
}
