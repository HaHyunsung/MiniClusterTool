using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using FabStack.Cluster;
using FabStack.Cluster.App;
using FabStack.Cluster.App.ViewModels;
using FabStack.Cluster.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Serilog;

namespace FabStack.Cluster.Ui
{
    // 제어기(WPF)의 시작점. 여기서 전체를 조립한다:
    // ClusterRuntime(DB·통신·장치·모듈·장비·알람) → ClusterSession(화면용 창구) → MainViewModel → MainWindow.
    // 가상 장비(FabStack.Cluster.Simulator)와는 TCP로만 이어진다
    public partial class App : Application
    {
        #region Fields
        private static readonly TimeSpan RefreshPeriod = TimeSpan.FromMilliseconds(100);

        private ServiceProvider? services;
        private DispatcherTimer? refreshTimer;
        private bool scanFailureShown;
        #endregion

        #region Methods
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);

            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.File("logs/host-.log", rollingInterval: RollingInterval.Day)
                .CreateLogger();

            // 처리되지 않은 예외는 로그에 남기고 내용을 보여 준다
            DispatcherUnhandledException += (_, args) =>
            {
                Log.Error(args.Exception, "처리되지 않은 예외");
                MessageBox.Show(args.Exception.ToString(), "FabStack 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            };

            // 1. DI 컨테이너에 만드는 방법을 등록한다. 실제 생성은 처음 꺼낼 때 의존 순서대로 일어난다
            ServiceCollection collection = new ServiceCollection();
            collection.AddSingleton(_ => new ClusterRuntime(new RuntimeOptions()));
            // 저장소와 이력 조회는 인터페이스로 내놓는다. 화면 계층(App)은 DB가 SQLite인지 모른다
            collection.AddSingleton<IRecipeRepository>(provider => provider.GetRequiredService<ClusterRuntime>().Recipes);
            collection.AddSingleton<ILotRecipeRepository>(provider => provider.GetRequiredService<ClusterRuntime>().LotRecipes);
            collection.AddSingleton<IHistoryQueries>(provider => provider.GetRequiredService<ClusterRuntime>().Queries);
            collection.AddSingleton<IClusterSession>(provider =>
            {
                ClusterRuntime built = provider.GetRequiredService<ClusterRuntime>();
                return new ClusterSession(built.Tool, built.Mode, built.Alarms, () => built.Equipment.Connected, built.ScanCycle,
                                          built.LotRecipes, built.Recipes);
            });
            collection.AddClusterViewModels();
            collection.AddSingleton<IUserPrompt, MessageBoxPrompt>();
            collection.AddSingleton<MainWindow>();
            services = collection.BuildServiceProvider();

            // 2. 조립 → 통신·스캔 시작
            ClusterRuntime runtime = services.GetRequiredService<ClusterRuntime>();
            MainViewModel viewModel = services.GetRequiredService<MainViewModel>();
            runtime.Equipment.EventReceived += message => Log.Warning("장비 이벤트: {Device:l} {Text:l}", message.Device, message.Text);
            runtime.Start();
            Log.Information("제어기(WPF) 시작. {Host:l}:{Port} 접속 시도, DB {Path:l}",
                            runtime.Options.Host, runtime.Options.Port, runtime.Database.Path);

            // 3. 화면 갱신: 스캔(10ms)과 상관없이 100ms마다 스냅샷을 읽어 ViewModel에 넣는다.
            //    DispatcherTimer는 UI 스레드에서 돌기 때문에 ViewModel 속성을 그대로 바꿔도 된다
            viewModel.Refresh();
            refreshTimer = new DispatcherTimer { Interval = RefreshPeriod };
            refreshTimer.Tick += (_, _) => OnRefresh(runtime, viewModel);
            refreshTimer.Start();

            services.GetRequiredService<MainWindow>().Show();
        }

        private void OnRefresh(ClusterRuntime runtime, MainViewModel viewModel)
        {
            viewModel.Refresh();

            if (runtime.ScanCycle.Failure is Exception failure && !scanFailureShown)
            {
                scanFailureShown = true;
                Log.Error(failure, "스캔 중 예외로 정지");
                MessageBox.Show($"스캔이 예외로 멈췄습니다.\n{failure.Message}", "FabStack", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            refreshTimer?.Stop();

            // 컨테이너를 닫으면 ClusterRuntime이 스캔·통신·DB 기록을 멈춘다(DisposeAsync).
            // UI 스레드에서 바로 기다리면 await 뒤 이어지는 부분이 UI 스레드로 돌아오려다 서로 물린다. 그래서 다른 스레드에서 닫는다
            if (services is ServiceProvider provider)
                Task.Run(async () => await provider.DisposeAsync()).GetAwaiter().GetResult();

            Log.CloseAndFlush();
            base.OnExit(e);
        }
        #endregion
    }
}
