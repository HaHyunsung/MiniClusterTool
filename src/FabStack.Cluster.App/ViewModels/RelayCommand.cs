using System;
using System.Windows.Input;

namespace FabStack.Cluster.App.ViewModels
{
    // 버튼이 부르는 명령. 실행할 동작과 "지금 실행할 수 있는가"를 델리게이트로 받는다.
    // ICommand도 .NET 기본 라이브러리(System.ObjectModel)에 있다.
    // 버튼은 CanExecute가 false면 스스로 꺼지고, CanExecuteChanged가 오면 다시 물어본다
    public sealed class RelayCommand : ICommand
    {
        #region Fields
        private readonly Action execute;
        private readonly Func<bool>? canExecute;
        #endregion

        #region Events
        public event EventHandler? CanExecuteChanged;
        #endregion

        #region Constructor
        public RelayCommand(Action execute, Func<bool>? canExecute = null)
        {
            this.execute = execute;
            this.canExecute = canExecute;
        }
        #endregion

        #region Methods
        public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;

        public void Execute(object? parameter)
        {
            if (CanExecute(parameter)) execute();
        }

        // 실행 가능 여부가 바뀌었을 때 ViewModel이 부른다
        public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        #endregion
    }
}
