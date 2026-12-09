using System;
using System.Collections.Generic;
using System.Text;

namespace FabStack.Core
{
    public interface IScanCycle
    {
        void Register(Action scan);
    }

    // 스캔 바깥(UI·통신 스레드)에서 스캔 안의 객체를 만질 때 거치는 문.
    // 넘긴 동작은 스캔과 스캔 사이에 끼워서 실행된다. 명령(tool.Run 등)과 화면 표시용 상태 읽기에 쓴다
    public interface IScanInvoker
    {
        void Invoke(Action action);
        T Invoke<T>(Func<T> function);
    }
}
