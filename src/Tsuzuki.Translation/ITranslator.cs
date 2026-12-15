using System.Threading.Tasks;

namespace Tsuzuki.Translation
{
    public interface ITranslator
    {
        Task<string> TranslateTextAsync(string sourceText);
    }
}
