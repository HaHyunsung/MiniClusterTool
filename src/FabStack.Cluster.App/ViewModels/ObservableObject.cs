using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace FabStack.Cluster.App.ViewModels
{
    // ViewModel 공통부. 속성이 바뀌면 화면(바인딩)에 알린다.
    // INotifyPropertyChanged는 WPF가 아니라 .NET 기본 라이브러리에 있어서, ViewModel은 WPF 없이 테스트할 수 있다
    public abstract class ObservableObject : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler? PropertyChanged;

        // 값이 실제로 바뀐 경우에만 넣고 알린다. 바뀌었으면 true.
        // 화면은 100ms마다 전체 상태를 다시 받지만, 이 비교 덕분에 바뀐 항목만 다시 그린다
        protected bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
        {
            if (EqualityComparer<T>.Default.Equals(field, value)) return false;

            field = value;
            OnPropertyChanged(propertyName);
            return true;
        }

        protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
