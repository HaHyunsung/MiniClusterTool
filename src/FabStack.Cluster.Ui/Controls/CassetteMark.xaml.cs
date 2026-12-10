using System.Windows;
using System.Windows.Controls;

namespace FabStack.Cluster.Ui.Controls
{
    // 위에서 본 카세트 기호. 모양은 XAML에 있다
    public partial class CassetteMark : UserControl
    {
        #region Properties
        public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
            nameof(Text), typeof(string), typeof(CassetteMark), new PropertyMetadata(""));

        public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }      // 가운데 글자 (남은 장수)
        #endregion

        #region Constructor
        public CassetteMark()
        {
            InitializeComponent();
        }
        #endregion
    }
}
