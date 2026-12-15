using System.Windows;
using Tsuzuki.MVVM.Common;
using Tsuzuki.MVVM.ViewModels;

namespace Tsuzuki.Dialog.Stages
{
    public class DialogQuestionInteractionStage : ConditionalInteractionStage
    {
        public DialogQuestionInteractionStage(DialogService dialogService, string stageQuestion) : base(dialogService, async () =>
                (await dialogService.ShowDialogAsync(SimpleDialogViewModel.Create(stageQuestion, SimpleDialogTypes.Question))) == MessageBoxResult.OK)
        {
        }
    }
}
