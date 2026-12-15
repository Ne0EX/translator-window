using Tsuzuki.Infrastructure;

namespace Tsuzuki.Processing.Interfaces
{
    public interface IChatTextMediator
    {
        void SendText(string text, bool successful);

        void SendText(string text, TextTypes textType);

        void ClearTexts();

        // New: send original + translated
        void SendText(string original, string translated);
    }
}
