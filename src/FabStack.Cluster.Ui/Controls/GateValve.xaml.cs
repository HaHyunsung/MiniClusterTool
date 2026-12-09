using System.Windows;
using System.Windows.Controls;
using FabStack.Core;

namespace FabStack.Cluster.Ui.Controls
{
    // 게이트 밸브 기호. 모양과 색 규칙은 XAML에 있다
    public partial class GateValve : UserControl
    {
        #region Properties
        public static readonly DependencyProperty StateProperty = DependencyProperty.Register(
            nameof(State), typeof(ValveState), typeof(GateValve), new PropertyMetadata(ValveState.Closed));

        public static readonly DependencyProperty IsFaultedProperty = DependencyProperty.Register(
            nameof(IsFaulted), typeof(bool), typeof(GateValve), new PropertyMetadata(false));

        public ValveState State { get => (ValveState)GetValue(StateProperty); set => SetValue(StateProperty, value); }
        public bool IsFaulted { get => (bool)GetValue(IsFaultedProperty); set => SetValue(IsFaultedProperty, value); }
        #endregion

        #region Constructor
        public GateValve()
        {
            InitializeComponent();
        }
        #endregion
    }
}
