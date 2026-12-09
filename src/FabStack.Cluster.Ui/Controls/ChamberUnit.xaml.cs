using System.Windows;
using System.Windows.Controls;

namespace FabStack.Cluster.Ui.Controls
{
    // 챔버 한 기의 그림. 모양과 바인딩은 XAML에 있고, 여기는 밖에서 받는 값(속성)만 정의한다
    public partial class ChamberUnit : UserControl
    {
        #region Properties
        public static readonly DependencyProperty HasGasLinesProperty = DependencyProperty.Register(
            nameof(HasGasLines), typeof(bool), typeof(ChamberUnit), new PropertyMetadata(false));

        public bool HasGasLines { get => (bool)GetValue(HasGasLinesProperty); set => SetValue(HasGasLinesProperty, value); }  // 가스 밸브를 그린다 (PM)
        #endregion

        #region Constructor
        public ChamberUnit()
        {
            InitializeComponent();
        }
        #endregion
    }
}
