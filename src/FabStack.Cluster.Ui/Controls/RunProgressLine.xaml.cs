using System.Windows.Controls;

namespace FabStack.Cluster.Ui.Controls
{
    // 진행 현황 한 줄(레시피, 몇 중 몇, 걸린 시간, 막대). 모양과 바인딩은 XAML에 있다
    public partial class RunProgressLine : UserControl
    {
        #region Constructor
        public RunProgressLine()
        {
            InitializeComponent();
        }
        #endregion
    }
}
