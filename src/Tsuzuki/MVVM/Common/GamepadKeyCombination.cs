using SharpDX.XInput;

namespace Tsuzuki.MVVM.Common
{
    public struct GamepadKeyCombination
    {
        public GamepadKeyCode Key;

        public override string ToString()
        {
            return Key.ToString();
        }
    }
}
