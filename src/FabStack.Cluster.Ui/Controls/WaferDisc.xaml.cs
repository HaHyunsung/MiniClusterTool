using System.Windows;
using System.Windows.Controls;

namespace FabStack.Cluster.Ui.Controls
{
    // 웨이퍼 기호. 모양은 XAML에 있다
    public partial class WaferDisc : UserControl
    {
        #region Properties
        public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
            nameof(Text), typeof(string), typeof(WaferDisc), new PropertyMetadata("W1"));

        public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
            nameof(State), typeof(WaferState), typeof(WaferDisc), new PropertyMetadata(WaferState.Unprocessed));

        public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }                  // 웨이퍼 번호 글자
        public WaferState State { get => (WaferState)GetValue(StateProperty); set => SetValue(StateProperty, value); }
        #endregion

        #region Constructor
        public WaferDisc()
        {
            InitializeComponent();
        }
        #endregion
    }
}
