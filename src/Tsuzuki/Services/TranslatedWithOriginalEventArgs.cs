using System;

namespace Tsuzuki.Services
{
    public class TranslatedWithOriginalEventArgs : EventArgs
    {
        public string Original { get; set; }
        public string Translated { get; set; }
        public Tsuzuki.Infrastructure.TextTypes TextType { get; set; }

        public TranslatedWithOriginalEventArgs(string original, string translated, Tsuzuki.Infrastructure.TextTypes textType)
        {
            Original = original;
            Translated = translated;
            TextType = textType;
        }
    }
}
