using System.Windows;
using System.Windows.Controls;

namespace FabStack.Cluster.Ui.Controls
{
    // 모듈 표시창. 모양과 바인딩은 XAML에 있고, 여기는 밖에서 받는 값(속성)만 정의한다
    public partial class ModuleTag : UserControl
    {
        #region Properties
        public static readonly DependencyProperty ShowHeaterProperty = DependencyProperty.Register(
            nameof(ShowHeater), typeof(bool), typeof(ModuleTag), new PropertyMetadata(false));

        public bool ShowHeater { get => (bool)GetValue(ShowHeaterProperty); set => SetValue(ShowHeaterProperty, value); }     // 온도·히터 줄을 보인다 (PM)

        public static readonly DependencyProperty ShowElevatorProperty = DependencyProperty.Register(
            nameof(ShowElevator), typeof(bool), typeof(ModuleTag), new PropertyMetadata(false));

        public bool ShowElevator { get => (bool)GetValue(ShowElevatorProperty); set => SetValue(ShowElevatorProperty, value); }   // Z축 줄을 보인다 (LL)
        #endregion

        #region Constructor
        public ModuleTag()
        {
            InitializeComponent();
        }
        #endregion
    }
}
