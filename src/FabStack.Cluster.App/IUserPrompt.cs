namespace FabStack.Cluster.App
{
    // 되돌릴 수 없는 조작 전에 운전자에게 한 번 더 묻는 창구. 화면 쪽(WPF)이 메시지 상자로 구현한다.
    // ViewModel이 화면 기술을 모르게 하려고 인터페이스로 둔다
    public interface IUserPrompt
    {
        bool Confirm(string title, string message);     // 예를 누르면 true
    }
}
