using System.Net;
using Tsuzuki.Translation.Configuration;
using Tsuzuki.Utils.Http;

namespace Tsuzuki.Translation.Deepl
{
    public sealed class DeeplContainer : TranslationContainer
    {
        public HttpReader Reader { get; private set; }

        public DeeplContainer(bool isPrimary = false) : base(isPrimary)
        {
            Reader = CreateReader();
        }

        public override void Block()
        {
            base.Block();
            Reader.Cookies = new CookieContainer();
        }

        private HttpReader CreateReader()
        {
            var deeplReader = new HttpReader();
            deeplReader.ThrowExceptions = false;
            deeplReader.ContentType = "application/json";
            deeplReader.Accept = "*/*";
            deeplReader.UserAgent = "Tsuzuki";

            return deeplReader;
        }
    }
}
