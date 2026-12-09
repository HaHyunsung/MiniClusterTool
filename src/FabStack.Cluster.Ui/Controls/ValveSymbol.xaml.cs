using System.Windows;
using System.Windows.Controls;
using FabStack.Core;

namespace FabStack.Cluster.Ui.Controls
{
    // 밸브 기호. 모양과 색 규칙은 XAML에 있고, 여기는 밖에서 받는 값(속성)만 정의한다
    public partial class ValveSymbol : UserControl
    {
        #region Properties
        public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
            nameof(State), typeof(ValveState), typeof(ValveSymbol), new PropertyMetadata(ValveState.Closed));

        public static readonly DependencyProperty IsFaultedProperty = DependencyProperty.Register(
            nameof(IsFaulted), typeof(bool), typeof(ValveSymbol), new PropertyMetadata(false));

        public static readonly DependencyProperty IsRoundProperty = DependencyProperty.Register(
            nameof(IsRound), typeof(bool), typeof(ValveSymbol), new PropertyMetadata(false));

        public ValveState State { get => (ValveState)GetValue(StateProperty); set => SetValue(StateProperty, value); }
        public bool IsFaulted { get => (bool)GetValue(IsFaultedProperty); set => SetValue(IsFaultedProperty, value); }
        public bool IsRound { get => (bool)GetValue(IsRoundProperty); set => SetValue(IsRoundProperty, value); }      // 둥근 모양으로 그린다
        #endregion

        #region Constructor
        public ValveSymbol()
        {
            InitializeComponent();
        }
        #endregion
    }
}
