using System;
using System.IO;

namespace FolderRewind.Services;

// Retired template submission used a dedicated file. No other store is touched.
internal static class GitHubSecretStoreService
{
    private static string StorePath => Path.Combine(ConfigService.ConfigDirectory, "github_secure_store.dat");
    public static bool Exists => File.Exists(StorePath);

    public static void ClearAuthorization()
    {
        if (ConfigService.IsRecoveryMode) throw new InvalidOperationException(I18n.GetString("Config_MutationDisabledInRecovery"));
        File.Delete(StorePath);
    }
}
