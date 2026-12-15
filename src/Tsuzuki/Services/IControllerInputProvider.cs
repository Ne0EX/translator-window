using SharpDX.XInput;
using System;
using Tsuzuki.HotKeys;

namespace Tsuzuki.Services
{
    public interface IControllerInputProvider
    {
        event EventHandler<GamepadKeyPressedEventArgs> KeyDown;
        event EventHandler<GamepadKeyPressedEventArgs> KeyUp;

        void RegisterHotKey(GamepadHotKey hotKey);
        void UnregisterHotKey(GamepadHotKey hotKey);
        void ReassignHotKey(GamepadHotKey hotKey);
    }
}
