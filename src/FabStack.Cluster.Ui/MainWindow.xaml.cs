using System.Windows;
using FabStack.Cluster.App.ViewModels;

namespace FabStack.Cluster.Ui
{
    // 코드비하인드에는 화면과 ViewModel을 잇는 한 줄만 둔다. 나머지는 전부 XAML 바인딩이다
    public partial class MainWindow : Window
    {
        public MainWindow(MainViewModel viewModel)
        {
            InitializeComponent();
            DataContext = viewModel;
        }
    }
}
