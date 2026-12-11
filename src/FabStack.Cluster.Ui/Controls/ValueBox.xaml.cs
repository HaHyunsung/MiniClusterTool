using System.Windows;
using System.Windows.Controls;

namespace FabStack.Cluster.Ui.Controls
{
    // 값 표시창 한 칸. 모양은 XAML에 있고, 여기는 밖에서 받는 값(속성)만 정의한다
    public partial class ValueBox : UserControl
    {
        #region Properties
        public static readonly DependencyProperty LabelProperty = DependencyProperty.Register(
            nameof(Label), typeof(string), typeof(ValueBox), new PropertyMetadata(""));

        public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
            nameof(Value), typeof(string), typeof(ValueBox), new PropertyMetadata(""));

        public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }     // 항목 이름
        public string Value { get => (string)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }     // 값
        #endregion

        #region Constructor
        public ValueBox()
        {
            InitializeComponent();
        }
        #endregion
    }
}
