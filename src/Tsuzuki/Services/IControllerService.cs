using SharpDX.XInput;
using System;
using Tsuzuki.HotKeys;

namespace Tsuzuki.Services
{
    public interface IControllerService
    {
        ObservablePipe<Keystroke> EventPipe { get; }

        bool IsListening { get; }

        bool TryChangeListenState(bool enabled);
    }
}
