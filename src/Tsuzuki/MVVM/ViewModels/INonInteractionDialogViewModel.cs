using System;

namespace Tsuzuki.MVVM.ViewModels
{
    public interface INonInteractionDialogViewModel
    {
        bool IsClosed { get; }

        event EventHandler DialogIsClosed;
    }
}
