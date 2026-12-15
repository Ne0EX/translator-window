using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tsuzuki.Configuration;
using Tsuzuki.HotKeys;
using Tsuzuki.Infrastructure.Encryption;
using Tsuzuki.OCR.Configuration;
using Tsuzuki.Translation.Configuration;
using Tsuzuki.TTS;

namespace Tsuzuki.Utils
{
    public static class ServiceCollectionExtensions
    {
        public static void AddConfigurationStorage(this ServiceCollection serviceCollection)
        {
            serviceCollection.AddSingleton<ConfigurationStorage>(sc =>
            {
                var confStorage = new ConfigurationStorage(sc, sc.GetService<IEncryptionService>(), sc.GetService<ILogger<ConfigurationStorage>>());
                confStorage.RegisterConfiguration<ChatWindowConfiguration>();
                confStorage.RegisterConfiguration<OcrGeneralConfiguration>();
                confStorage.RegisterConfiguration<TranslationConfiguration>();
                confStorage.RegisterConfiguration<TtsConfiguration>();
                confStorage.RegisterConfiguration<SystemConfiguration>();
                confStorage.RegisterConfiguration<HotKeysConfiguration>();

                return confStorage;
            });
        }
    }
}
