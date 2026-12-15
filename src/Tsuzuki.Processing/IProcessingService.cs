using System.Drawing;

namespace Tsuzuki.Processing
{
    public interface IProcessingService
    {
        bool IsStarted { get; }

        void StartProcessing();

        void ProcessOnce(RectangleF captureArea);

        void StopProcessing();
    }
}
