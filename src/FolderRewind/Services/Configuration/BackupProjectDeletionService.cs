using FolderRewind.History.Application;
using FolderRewind.Models;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services;

internal static class BackupProjectDeletionService
{
    internal static async Task DeleteAsync(BackupConfig project, CancellationToken token)
    {
        await using (await NativeHistoryConfigurationOperationGate.EnterAsync(project.Id, token))
        {
            var current = ConfigService.CurrentConfig;
            var index = current.BackupConfigs.IndexOf(project);
            if (index < 0)
                throw new InvalidOperationException(I18n.GetString("SettingsProject_Stale"));

            var settings = current.GlobalSettings;
            var originalTracking = current.DiscoveryTracking;
            var originalRecipes = current.Recipes;
            var managerId = settings.LastManagerConfigId;
            var managerPath = settings.LastManagerFolderPath;
            var historyId = settings.LastHistoryConfigId;
            var historyPath = settings.LastHistoryFolderPath;
            var fallback = current.BackupConfigs.FirstOrDefault(item => item.Id != project.Id)?.Id ?? string.Empty;

            await ConfigEditTransaction.ApplyAsync(() =>
            {
                current.DiscoveryTracking = DiscoveryTrackingService.ForDeletion(originalTracking, project);
                current.Recipes = RecipeTrackingService.Detach(originalRecipes, project.Id);
                current.BackupConfigs.Remove(project);
                if (managerId == project.Id)
                {
                    settings.LastManagerConfigId = fallback;
                    settings.LastManagerFolderPath = string.Empty;
                }
                if (historyId == project.Id)
                {
                    settings.LastHistoryConfigId = fallback;
                    settings.LastHistoryFolderPath = string.Empty;
                }
            }, () =>
            {
                current.DiscoveryTracking = originalTracking;
                current.Recipes = originalRecipes;
                if (!current.BackupConfigs.Contains(project))
                    current.BackupConfigs.Insert(Math.Min(index, current.BackupConfigs.Count), project);
                settings.LastManagerConfigId = managerId;
                settings.LastManagerFolderPath = managerPath;
                settings.LastHistoryConfigId = historyId;
                settings.LastHistoryFolderPath = historyPath;
            }, () => ConfigService.SaveAsync(), I18n.GetString("Common_Failed"), token);
        }

        await NativeHistoryCoreGateway.DetachActiveConfigAsync(project.Id);
    }
}
