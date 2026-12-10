using System.Windows;
using FabStack.Cluster.App;

namespace FabStack.Cluster.Ui
{
    // IUserPrompt의 WPF 구현: 예/아니오 메시지 상자. 기본 버튼은 아니오다
    public sealed class MessageBoxPrompt : IUserPrompt
    {
        #region Methods
        public bool Confirm(string title, string message) =>
            MessageBox.Show(Application.Current?.MainWindow, message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No)
            == MessageBoxResult.Yes;
        #endregion
    }
}
