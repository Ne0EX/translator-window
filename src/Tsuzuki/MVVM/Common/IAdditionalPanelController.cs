using System;

namespace Tsuzuki.MVVM.Common
{
    public interface IAdditionalPanelController
    {
        event EventHandler<bool> PanelStateIsChanged;

        void ClosePanel();
    }
}
