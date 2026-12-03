using FolderRewind.Models;
using FolderRewind.History.Application;
using FolderRewind.History.Domain;
using FolderRewind.Services.KnotLink;
using FolderRewind.Services.Plugins;
using FolderRewind.Services.Plugins.V3;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.Services
{
    public static partial class KnotLinkService
    {
        #region 命令处理

        /// <summary>
        /// 处理远程命令
        /// 参考 MineBackup Console.cpp 的 ProcessCommand 函数
        /// </summary>
        private static async Task<string> ProcessCommandAsync(string commandStr)
        {
            var unsupportedProtocolError = GetUnsupportedProtocolError(commandStr);
            if (unsupportedProtocolError != null)
            {
                LogService.LogWarning(unsupportedProtocolError[6..], "KnotLink");
                return unsupportedProtocolError;
            }

            KnotLinkCommandRequest request;
            try
            {
                request = KnotLinkCommandParser.Parse(commandStr);
            }
            catch (KnotLinkCommandParseException ex)
            {
                LogService.LogError(I18n.Format("KnotLink_CommandParseFailed_Log", ex.Message), "KnotLink", ex);
                return KnotLinkKeyValueCodec.Serialize(new Dictionary<string, string?>
                {
                    ["status"] = "error",
                    ["message"] = ex.Message
                });
            }

            var context = new KnotLinkCommandContext(request);
            var command = request.Command;

            try
            {
                if (command is "HANDSHAKE_RESPONSE" or "WORLD_SAVED" or "WORLD_SAVE_AND_EXIT_COMPLETE" or "REJOIN_RESULT"
                    && MinecraftInteropService.Current is not null)
                    return KnotLinkProtocolFormatter.FormatError(context, I18n.GetString("MinecraftInterop_UpgradeRequired"));
                if (command is "BACKUP" or "BACKUP_ALL" or "RESTORE" or "MARK_IMPORTANT" or "AUTO_BACKUP"
                    && (request.GetBool("current_save") == true || context.Metadata.From == "minebackup.mod"
                        || TryResolveConfig(request, out var v2Config, out _) && v2Config is not null
                        && PluginV3ModelMapper.ToKind(v2Config).OwnerId.Value == PluginV3OfflineUpgradeService.MineRewindId))
                    return KnotLinkProtocolFormatter.FormatError(context, I18n.GetString("MinecraftInterop_UpgradeRequired"));
                var validation = KnotLinkCommandValidator.Validate(context);
                if (!validation.IsValid)
                {
                    return FormatValidationError(context, validation);
                }

                var optionError = KnotLinkCommandValidator.ValidateOptions(request);
                if (optionError is not null) return KnotLinkProtocolFormatter.FormatError(context, optionError);
                if (request.GetBool("current_save") == true)
                {
                    var target = await PluginV3CommandService.ResolveKnotLinkTargetAsync(command, request.Options).ConfigureAwait(false);
                    request = request.WithResolvedTarget(target);
                    context = new KnotLinkCommandContext(request);
                    if (!TryResolveConfig(request, out var resolvedConfig, out var targetError)
                        || !TryResolveFolder(request, resolvedConfig!, out _, out targetError))
                        return KnotLinkProtocolFormatter.FormatError(context, targetError);
                }
                if (KnotLinkCommandValidator.RequiresConversationMetadata(context.Command))
                    BroadcastCommandLifecycle(context, "command_accepted");

                if (request.ResolvedTarget is null && !string.Equals(command, "GET_CAPABILITIES", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(command, "PING", StringComparison.OrdinalIgnoreCase))
                {
                    var (v3Handled, v3Response) = await PluginV3CommandService.TryExecuteKnotLinkAsync(
                        command,
                        context.Request.Options).ConfigureAwait(false);
                    if (v3Handled)
                    {
                        return FormatCommandHandlerResponse(context, v3Response);
                    }
                }

                var response = await HandleV2CommandAsync(context).ConfigureAwait(false);
                return response != null
                    ? FormatCommandHandlerResponse(context, response)
                    : KnotLinkProtocolFormatter.FormatError(context, $"Unknown command '{command}'.");
            }
            catch (InvalidOperationException ex) when (TryFormatVersionSelectionError(ex.Message, out var message))
            {
                return FormatCommandHandlerResponse(context, "ERROR:" + message);
            }
            catch (Exception ex)
            {
                LogService.LogError(I18n.Format("KnotLink_CommandExecutionFailed_Log", command, ex.Message), "KnotLink", ex);
                if (!NotificationService.WasExceptionReported(ex)) NotificationService.ShowError(I18n.Format("KnotLink_CommandFailed_Notification", ex.Message));
                if (context.Metadata.HasConversation)
                {
                    BroadcastCommandLifecycle(context, "command_failed", new Dictionary<string, string?>
                    {
                        ["reason"] = "exception",
                        ["error"] = ex.Message
                    });
                    BroadcastEvent(context, "command_error", new Dictionary<string, string?>
                    {
                        ["command"] = command,
                        ["error"] = ex.Message
                    });
                    return KnotLinkProtocolFormatter.FormatError(context, ex.Message);
                }

                BroadcastEvent(context, "command_error", new Dictionary<string, string?>
                {
                    ["command"] = command,
                    ["error"] = ex.Message
                });
                return KnotLinkProtocolFormatter.FormatError(context, ex.Message);
            }
        }

        private static string? GetUnsupportedProtocolError(string? payload) =>
            KnotLinkCommandParser.HasV2CommandField(payload)
                ? null
                : "ERROR:KnotLink v1 is no longer supported. Please upgrade the caller to protocol v2 (cmd=...).";

        private static bool TryFormatVersionSelectionError(string code, out string message)
        {
            var resource = code switch
            {
                HistoryVersionFileSelector.InvalidReferenceError => "KnotLink_Error_InvalidVersionReference",
                HistoryVersionFileSelector.AmbiguousReferenceError => "KnotLink_Error_AmbiguousVersionReference",
                HistoryVersionFileSelector.AmbiguousFileNameError => "KnotLink_Error_AmbiguousBackupFileName",
                "history_version_not_found" => "KnotLink_Error_VersionNotFound",
                _ => null
            };
            message = resource is null ? string.Empty : $"{code} {I18n.GetString(resource)}";
            return resource is not null;
        }

        private static string VersionNotFoundResponse()
            => "ERROR:history_version_not_found: " + I18n.GetString("KnotLink_Error_VersionNotFound");

        private static async Task<string?> HandleV2CommandAsync(KnotLinkCommandContext context)
        {
            var request = context.Request;
            return request.Command switch
            {
                "LIST_CONFIGS" => await HandleListConfigs(context),
                "LIST_FOLDERS" => await HandleListFolders(context),
                "LIST_BACKUPS" => await HandleListBackups(context),
                "LIST_VERSIONS" => await HandleListVersions(context),
                "GET_CONFIG" => await HandleGetConfig(context),
                "GET_STATUS" => await HandleGetStatus(context),
                "GET_CAPABILITIES" => HandleGetCapabilities(context),
                "PING" => HandlePing(),
                "BACKUP" => await HandleBackup(context),
                "RESTORE" => await HandleRestore(context),
                "BACKUP_ALL" => await HandleBackupAll(context),
                "AUTO_BACKUP" => await HandleAutoBackup(context),
                "STOP_AUTO_BACKUP" => await HandleStopAutoBackup(context),
                "MARK_IMPORTANT" => await HandleMarkImportant(context),
                "GET_IMPORTANCE" => await HandleGetImportance(context),
                _ => null
            };
        }

        private static string FormatValidationError(KnotLinkCommandContext context, KnotLinkCommandValidationResult validation)
        {
            var message = validation.Error switch
            {
                KnotLinkCommandValidationError.MissingConversationMetadata =>
                    I18n.Format("KnotLink_Error_MissingConversationMetadata", string.Join(", ", validation.MissingMetadataKeys)),
                _ => "Invalid parameterized command."
            };

            return KnotLinkProtocolFormatter.FormatError(context, message);
        }

        private static string FormatCommandHandlerResponse(KnotLinkCommandContext context, string response)
        {
            if (response.StartsWith("status=", StringComparison.OrdinalIgnoreCase)) return response;

            if (response.StartsWith("ERROR:", StringComparison.OrdinalIgnoreCase)
                && KnotLinkCommandValidator.RequiresConversationMetadata(context.Command)
                && context.Metadata.HasConversation)
            {
                BroadcastCommandLifecycle(context, "command_failed", new Dictionary<string, string?>
                {
                    ["reason"] = "handler_error",
                    ["message"] = response[6..]
                });
            }

            return KnotLinkProtocolFormatter.FormatHandlerResponse(
                context,
                response,
                IsDataResponseCommand(context.Command));
        }

        private static bool IsDataResponseCommand(string command)
        {
            return string.Equals(command, "LIST_CONFIGS", StringComparison.OrdinalIgnoreCase)
                || string.Equals(command, "LIST_FOLDERS", StringComparison.OrdinalIgnoreCase)
                || string.Equals(command, "LIST_BACKUPS", StringComparison.OrdinalIgnoreCase)
                || string.Equals(command, "GET_CONFIG", StringComparison.OrdinalIgnoreCase)
                || string.Equals(command, "GET_STATUS", StringComparison.OrdinalIgnoreCase);
        }


        private static string HandleGetCapabilities(KnotLinkCommandContext? context)
        {
            if (context == null)
            {
                throw new ArgumentNullException(nameof(context));
            }

            var funcList = KnotLinkFuncListService.BuildRuntime(_activeAppId, _activeOpenSocketId, _activeSignalId);
            var json = KnotLinkFuncListService.Serialize(funcList);
            var fields = new Dictionary<string, string?>
            {
                ["content_type"] = "application/json",
                ["encoding"] = "percent",
                ["manifest_version"] = KnotLinkFuncListService.ManifestVersion,
                ["func_list"] = json
            };
            return KnotLinkProtocolFormatter.FormatOk(context, fields);
        }

        #region 命令处理器实现

        /// <summary>
        /// 心跳检测
        /// </summary>
        private static string HandlePing()
        {
            return "OK:PONG";
        }

        private static Task<string> HandleListConfigs(KnotLinkCommandContext context)
        {
            var configs = ConfigService.CurrentConfig?.BackupConfigs;
            var data = configs == null || configs.Count == 0
                ? string.Empty
                : string.Join(';', configs.Select(config => $"{config.Id},{config.Name}"));

            BroadcastEvent(context, "list_configs", new Dictionary<string, string?>
            {
                ["data"] = data
            });
            return Task.FromResult("OK:" + data);
        }

        private static Task<string> HandleListFolders(KnotLinkCommandContext context)
        {
            if (!TryResolveConfig(context.Request, out var config, out var error))
            {
                return Task.FromResult(error);
            }

            var data = string.Join(';', config!.SourceFolders.Select(folder => folder.DisplayName));
            BroadcastEvent(context, "list_folders", new Dictionary<string, string?>
            {
                ["config"] = config.Id,
                ["data"] = data
            });
            return Task.FromResult("OK:" + data);
        }

        private static async Task<string> HandleListBackups(KnotLinkCommandContext context)
        {
            var request = context.Request;
            if (!TryResolveConfig(request, out var config, out var error))
            {
                return error;
            }

            if (!TryResolveFolder(request, config!, out var folder, out error))
            {
                return error;
            }

            if (!Guid.TryParse(folder!.Id, out var sourceGuid) || sourceGuid == Guid.Empty)
                return "ERROR:Managed source has no stable identity.";
            var data = string.Join(';', await NativeHistoryCoreGateway.ListBackupFilesAsync(
                config!.Id,
                new SourceId(sourceGuid)).ConfigureAwait(false));

            BroadcastEvent(context, "list_backups", new Dictionary<string, string?>
            {
                ["config"] = config.Id,
                ["folder"] = folder.DisplayName,
                ["data"] = data
            });
            return "OK:" + data;
        }

        private static async Task<string> HandleListVersions(KnotLinkCommandContext context)
        {
            if (!TryResolveConfig(context.Request, out var config, out var error)) return error;
            if (!TryResolveFolder(context.Request, config!, out var folder, out error)) return error;
            if (!Guid.TryParse(folder!.Id, out var source) || source == Guid.Empty) return "ERROR:invalid_source_identity";
            var versions = await NativeHistoryCoreGateway.ListVersionsAsync(config!.Id, new(source)).ConfigureAwait(false);
            var data = JsonSerializer.Serialize(versions.Select(v => new Dictionary<string, string?>
            { ["version_id"] = v.VersionId.ToString(), ["file"] = v.FileName, ["important"] = v.IsPinned ? "true" : "false" }).ToArray());
            BroadcastEvent(context, "list_versions", new Dictionary<string, string?> { ["config"] = config.Id, ["folder"] = folder.DisplayName, ["data"] = data });
            return KnotLinkProtocolFormatter.FormatOk(context, new Dictionary<string, string?> { ["data"] = data });
        }

        private static Task<string> HandleGetConfig(KnotLinkCommandContext context)
        {
            if (!TryResolveConfig(context.Request, out var config, out var error))
            {
                return Task.FromResult(error);
            }

            var data = $"name={config!.Name};backup_mode={config.Archive.Mode};format={config.Archive.Format};keep_count={config.Archive.KeepCount}";
            BroadcastEvent(context, "get_config", new Dictionary<string, string?>
            {
                ["config"] = config.Id,
                ["name"] = config.Name,
                ["backup_mode"] = config.Archive.Mode.ToString(),
                ["format"] = config.Archive.Format,
                ["keep_count"] = config.Archive.KeepCount.ToString()
            });
            return Task.FromResult("OK:" + data);
        }

        private static Task<string> HandleGetStatus(KnotLinkCommandContext context)
        {
            var data = $"enabled={IsEnabled};initialized={IsInitialized};active_auto_backups={_activeAutoBackups.Count};active_tasks={BackupService.ActiveTasks.Count}";
            BroadcastEvent(context, "status", new Dictionary<string, string?>
            {
                ["enabled"] = IsEnabled.ToString(),
                ["initialized"] = IsInitialized.ToString(),
                ["active_auto_backups"] = _activeAutoBackups.Count.ToString(),
                ["active_tasks"] = BackupService.ActiveTasks.Count.ToString()
            });
            return Task.FromResult("OK:" + data);
        }

        private static Task<string> HandleBackup(KnotLinkCommandContext context)
        {
            var request = context.Request;
            if (!TryResolveConfig(request, out var config, out var error))
            {
                return Task.FromResult(error);
            }

            if (!TryResolveFolder(request, config!, out var folder, out error))
            {
                return Task.FromResult(error);
            }

            if (!TryCreateBackupOperationConfig(request, config!, out var effectiveConfig, out error))
                return Task.FromResult("ERROR:" + error);
            if (!TryGetBoolOption(request, "protect", false, out var protect, out error)) return Task.FromResult(error);
            var comment = request.GetStringOrDefault("comment");
            var effectiveFolder = ResolveEquivalentFolder(effectiveConfig, folder!);

            _ = Task.Run(async () =>
            {
                using var scope = PushCommandContext(context);
                try
                {
                    await BackupService.BackupFolderAsync(
                        effectiveConfig,
                        effectiveFolder,
                        BackupInvocationOptions.ForRemote().WithComment(comment).WithProtection(protect));
                }
                catch (Exception ex)
                {
                    LogService.LogError(I18n.Format("KnotLink_CommandExecutionFailed_Log", request.Command, ex.Message), "KnotLink", ex);
                    if (!NotificationService.WasExceptionReported(ex)) NotificationService.ShowError(I18n.Format("KnotLink_CommandFailed_Notification", ex.Message));
                    BroadcastCommandLifecycle(context, "command_failed", new Dictionary<string, string?>
                    {
                        ["reason"] = "exception",
                        ["error"] = ex.Message
                    });
                    BroadcastEvent(context, "backup_failed", new Dictionary<string, string?>
                    {
                        ["config"] = config!.Id,
                        ["folder"] = folder!.DisplayName,
                        ["error"] = ex.Message
                    });
                }
            });

            return Task.FromResult($"OK:Backup started for folder '{folder!.DisplayName}'");
        }

        private static async Task<string> HandleRestore(KnotLinkCommandContext context)
        {
            var request = context.Request;
            if (!TryResolveConfig(request, out var config, out var error))
            {
                return error;
            }

            if (!TryResolveFolder(request, config!, out var folder, out error))
            {
                return error;
            }

            var backupFile = request.GetString("file");
            if (!TryResolveRestoreMode(request, out var mode, out error)) return error;
            var restoreWhitelist = request.GetList("restore_whitelist");
            string[] preservePaths;
            try { preservePaths = RestorePreservePaths.Normalize(request.GetRestorePreservePaths()); }
            catch (Exception ex) { return $"ERROR:invalid_preserve_path:{ex.Message}"; }
            try { PathRuleMatcher.ValidateRules(config!.Filters.RestoreWhitelist.Concat(restoreWhitelist.Select(FolderRewind.Plugin.Abstractions.PathFilterRule.Legacy)), restore: true); }
            catch (Exception ex) { return $"ERROR:invalid_filter_rule:{ex.Message}"; }
            var options = new FolderRewind.Plugin.Abstractions.RestoreRequestOptions
            {
                PreservePlayerDataOverride = request.HasOption("preserve_player_data") ? request.GetBool("preserve_player_data") : null,
                Mode = mode.ToString().ToLowerInvariant(),
                RestoreWhitelist = restoreWhitelist.ToArray(),
                RestorePreservePaths = preservePaths
            };
            if (!Guid.TryParse(folder!.Id, out var sourceGuid) || sourceGuid == Guid.Empty)
                return "ERROR:invalid_source_identity";
            VersionId? versionId = null;
            if (!string.IsNullOrWhiteSpace(backupFile) || request.HasOption("version_id"))
            {
                var version = await ResolveVersionSelectorAsync(config!, new(sourceGuid), request).ConfigureAwait(false);
                if (version is null) return VersionNotFoundResponse();
                versionId = version.VersionId;
            }

            var preparation = await NativeHistoryApplicationService.PrepareVersionRestoreAsync(config!, folder!, versionId, mode)
                .ConfigureAwait(false);
            if (preparation.Target is not { } target)
            {
                LogService.LogWarning(preparation.Diagnostic, "KnotLink");
                return "ERROR:" + preparation.Diagnostic;
            }
            options = options with { Mode = target.EffectiveMode.ToString().ToLowerInvariant() };

            _ = Task.Run(async () =>
            {
                using var scope = PushCommandContext(context);
                try
                {
                    BroadcastCommandLifecycle(context, "command_started");
                    BroadcastEvent(context, "restore_started", new Dictionary<string, string?>
                        { ["config"] = config!.Id, ["folder"] = folder!.DisplayName });
                    var restored = await NativeHistoryApplicationService.ExecutePreparedRestoreAsync(config!, folder!, target,
                        options: options).ConfigureAwait(false);
                    if (!restored.Succeeded && restored.Status != HistoryRestoreStatus.NoChanges)
                    {
                        LogService.LogWarning(I18n.Format("KnotLink_CommandExecutionFailed_Log", request.Command, restored.Diagnostic), "KnotLink");
                        NotificationService.ShowError(I18n.Format("KnotLink_CommandFailed_Notification", restored.Diagnostic));
                        BroadcastRestoreFailure(context, config!.Id, folder!.DisplayName, restored.Status.ToString(), restored.Diagnostic);
                        return;
                    }
                    BroadcastEvent(context, "restore_success", new Dictionary<string, string?>
                        { ["config"] = config!.Id, ["folder"] = folder!.DisplayName, ["result"] = restored.Status.ToString() });
                    BroadcastCommandLifecycle(context, "command_completed", new Dictionary<string, string?>
                        { ["result"] = restored.Status.ToString() });
                }
                catch (Exception ex)
                {
                    LogService.LogError(I18n.Format("KnotLink_CommandExecutionFailed_Log", request.Command, ex.Message), "KnotLink", ex);
                    if (!NotificationService.WasExceptionReported(ex)) NotificationService.ShowError(I18n.Format("KnotLink_CommandFailed_Notification", ex.Message));
                    BroadcastRestoreFailure(context, config!.Id, folder!.DisplayName, "exception", ex.Message);
                }
            });

            return
                $"OK:Restore started for folder '{folder!.DisplayName}';" +
                $"requested_mode={mode.ToString().ToLowerInvariant()};" +
                $"effective_mode={target.EffectiveMode.ToString().ToLowerInvariant()}";
        }

        private static void BroadcastRestoreFailure(KnotLinkCommandContext context, string configId, string folder,
            string reason, string diagnostic)
        {
            BroadcastCommandLifecycle(context, "command_failed", new Dictionary<string, string?>
                { ["reason"] = reason, ["error"] = diagnostic });
            BroadcastEvent(context, "restore_failed", new Dictionary<string, string?>
                { ["config"] = configId, ["folder"] = folder, ["error"] = diagnostic });
        }

        private static Task<string> HandleBackupAll(KnotLinkCommandContext context)
        {
            var request = context.Request;
            if (!TryResolveConfig(request, out var config, out var error))
            {
                return Task.FromResult(error);
            }

            var comment = request.GetStringOrDefault("comment");
            if (!TryCreateBackupOperationConfig(request, config!, out var effectiveConfig, out error))
                return Task.FromResult("ERROR:" + error);

            BroadcastEvent(context, "backup_all_started", new Dictionary<string, string?>
            {
                ["config"] = config!.Id
            });

            _ = Task.Run(async () =>
            {
                using var scope = PushCommandContext(context);
                try
                {
                    BroadcastCommandLifecycle(context, "command_started");
                    var outcome = await BackupService.BackupConfigAsync(
                        effectiveConfig,
                        BackupInvocationOptions.ForRemote().WithComment(comment));

                    var result = outcome.ProtocolResult;
                    if (!outcome.IsSuccessful)
                    {
                        BroadcastEvent(context, "backup_all_failed", new Dictionary<string, string?>
                        {
                            ["config"] = config.Id,
                            ["error"] = result
                        });
                        BroadcastCommandLifecycle(context, "command_failed", new Dictionary<string, string?>
                        {
                            ["reason"] = result
                        });
                        return;
                    }
                    var completionFields = outcome.ToProtocolFields();
                    completionFields["config"] = config.Id;
                    BroadcastEvent(context, "backup_all_completed", completionFields);
                    BroadcastCommandLifecycle(context, "command_completed", completionFields);
                }
                catch (Exception ex)
                {
                    LogService.LogError(I18n.Format("KnotLink_CommandExecutionFailed_Log", request.Command, ex.Message), "KnotLink", ex);
                    if (!NotificationService.WasExceptionReported(ex)) NotificationService.ShowError(I18n.Format("KnotLink_CommandFailed_Notification", ex.Message));
                    BroadcastEvent(context, "backup_all_failed", new Dictionary<string, string?>
                    {
                        ["config"] = config.Id,
                        ["error"] = ex.Message
                    });
                    BroadcastCommandLifecycle(context, "command_failed", new Dictionary<string, string?>
                    {
                        ["reason"] = "exception",
                        ["error"] = ex.Message
                    });
                }
            });

            return Task.FromResult($"OK:Backup all started for config '{config.Name}'");
        }

        private static Task<string> HandleAutoBackup(KnotLinkCommandContext context)
        {
            var request = context.Request;
            if (!TryResolveConfig(request, out var config, out var error)) return Task.FromResult(error);
            if (!TryResolveFolder(request, config!, out var folder, out error)) return Task.FromResult(error);

            var intervalText = request.GetString("interval_minutes");
            if (!int.TryParse(intervalText, out var intervalMinutes) || intervalMinutes < 1)
            {
                return Task.FromResult("ERROR:" + I18n.GetString("KnotLink_Error_InvalidInterval"));
            }

            if (!TryCreateBackupOperationConfig(request, config!, out var effectiveConfig, out error))
                return Task.FromResult("ERROR:" + error);
            // Freeze the one-shot options, not the user's mutable configuration instance.
            effectiveConfig = BackupConfigCloneService.CloneForRuntimeMutation(effectiveConfig, "Could not snapshot automatic backup options.");
            var effectiveFolder = ResolveEquivalentFolder(effectiveConfig, folder!);
            var comment = request.GetStringOrDefault("comment", "Auto backup via KnotLink");
            var expectedSignature = NativeHistoryConfigLease.Signature(config!);

            var taskKey = (config!.Id, folder!.Id);
            var cts = new CancellationTokenSource();
            if (!_activeAutoBackups.TryAdd(taskKey, cts))
            {
                cts.Dispose();
                return Task.FromResult("ERROR:An auto-backup task is already running for this folder.");
            }

            _ = Task.Run(async () =>
            {
                LogService.Log(I18n.Format("KnotLink_AutoBackupStarted", folder.DisplayName, intervalMinutes));
                BroadcastCommandLifecycle(context, "command_started");

                try
                {
                    while (!cts.Token.IsCancellationRequested)
                    {
                        try
                        {
                            await Task.Delay(TimeSpan.FromMinutes(intervalMinutes), cts.Token);
                            if (cts.Token.IsCancellationRequested) break;

                            LogService.Log(I18n.Format("KnotLink_AutoBackupExecute", folder.DisplayName));
                            using (PushCommandContext(context))
                            {
                                var registered = ConfigService.CurrentConfig.BackupConfigs.FirstOrDefault(value => value.Id == config!.Id);
                                if (registered is null || NativeHistoryConfigLease.Signature(registered) != expectedSignature)
                                {
                                    cts.Cancel();
                                    throw new InvalidOperationException("Automatic backup target configuration changed; restart the task.");
                                }
                                await BackupService.BackupFolderAsync(effectiveConfig, effectiveFolder,
                                    BackupInvocationOptions.ForAutomatic().WithComment(comment));
                            }
                            BroadcastEvent(context, "auto_backup_executed", new Dictionary<string, string?>
                            {
                                ["config"] = config.Id,
                                ["folder"] = folder.DisplayName
                            });
                        }
                        catch (OperationCanceledException)
                        {
                            break;
                        }
                        catch (Exception ex)
                        {
                            LogService.Log(I18n.Format("KnotLink_AutoBackupFailed", ex.Message));
                            if (!NotificationService.WasExceptionReported(ex)) NotificationService.ShowError(I18n.Format("KnotLink_CommandFailed_Notification", ex.Message));
                            BroadcastEvent(context, "auto_backup_error", new Dictionary<string, string?>
                            {
                                ["config"] = config.Id,
                                ["folder"] = folder.DisplayName,
                                ["error"] = ex.Message
                            });
                        }
                    }
                }
                finally
                {
                    _activeAutoBackups.TryRemove(new KeyValuePair<(string configId, string folderId), CancellationTokenSource>(taskKey, cts));
                    LogService.Log(I18n.Format("KnotLink_AutoBackupStopped", folder.DisplayName));
                    BroadcastCommandLifecycle(context, "command_completed");
                }
            });

            BroadcastEvent(context, "auto_backup_started", new Dictionary<string, string?>
            {
                ["config"] = config.Id,
                ["folder"] = folder.DisplayName,
                ["interval"] = intervalMinutes.ToString()
            });
            return Task.FromResult($"OK:Auto-backup started for folder '{folder.DisplayName}' with interval of {intervalMinutes} minutes.");
        }

        private static Task<string> HandleStopAutoBackup(KnotLinkCommandContext context)
        {
            var request = context.Request;
            if (!TryResolveConfig(request, out var config, out var error)) return Task.FromResult(error);
            if (!TryResolveFolder(request, config!, out var folder, out error)) return Task.FromResult(error);

            var taskKey = (config!.Id, folder!.Id);
            if (!_activeAutoBackups.TryRemove(taskKey, out var cts))
            {
                return Task.FromResult("ERROR:No active auto-backup task found for this folder.");
            }

            cts.Cancel();
            BroadcastEvent(context, "auto_backup_stopped", new Dictionary<string, string?>
            {
                ["config"] = config.Id,
                ["folder"] = folder.DisplayName
            });
            BroadcastCommandLifecycle(context, "command_completed");
            return Task.FromResult($"OK:Auto-backup task for folder '{folder.DisplayName}' has been stopped.");
        }

        private static Task<FolderRewind.History.Application.TimelineEntrySummary?> ResolveVersionSelectorAsync(BackupConfig config,
            SourceId source, KnotLinkCommandRequest request)
        {
            if (request.GetString("version_id") is { Length: > 0 } value)
                return NativeHistoryCoreGateway.FindVersionByIdAsync(config.Id, source, new(Guid.Parse(value)));
            return NativeHistoryCoreGateway.FindVersionByFileAsync(config.Id, source, request.GetString("file") ?? "");
        }

        private static async Task<string> GetVersionResponseFileAsync(BackupConfig config, SourceId source,
            KnotLinkCommandRequest request, TimelineEntrySummary entry)
        {
            if (request.GetString("file") is { Length: > 0 } selector) return selector;
            var references = await NativeHistoryCoreGateway.GetBackupFileReferencesAsync(config.Id, source).ConfigureAwait(false);
            return references.TryGetValue(entry.VersionId, out var reference)
                ? reference : throw new InvalidOperationException("history_version_not_found");
        }

        private static async Task<string> HandleGetImportance(KnotLinkCommandContext context)
        {
            var request = context.Request;
            if (!TryResolveConfig(request, out var config, out var error)) return error;
            if (!TryResolveFolder(request, config!, out var folder, out error)) return error;
            if (!request.HasOption("version_id") && string.IsNullOrWhiteSpace(request.GetString("file"))) return "ERROR:missing_version_selector";
            if (!Guid.TryParse(folder!.Id, out var source) || source == Guid.Empty) return "ERROR:invalid_source_identity";
            var entry = await ResolveVersionSelectorAsync(config!, new(source), request).ConfigureAwait(false);
            if (entry is null) return VersionNotFoundResponse();
            var file = await GetVersionResponseFileAsync(config!, new(source), request, entry).ConfigureAwait(false);
            return KnotLinkProtocolFormatter.FormatOk(context, new Dictionary<string, string?>
            { ["version_id"] = entry.VersionId.ToString(), ["file"] = file, ["important"] = entry.IsPinned ? "true" : "false" });
        }

        private static async Task<string> HandleMarkImportant(KnotLinkCommandContext context)
        {
            var request = context.Request;
            if (!TryGetBoolOption(request, "important", true, out var important, out var error)) return error;
            if (!TryResolveConfig(request, out var config, out error)) return error;
            if (!TryResolveFolder(request, config!, out var folder, out error)) return error;
            if (!request.HasOption("version_id") && string.IsNullOrWhiteSpace(request.GetString("file"))) return "ERROR:missing_version_selector";
            if (!Guid.TryParse(folder!.Id, out var source) || source == Guid.Empty) return "ERROR:invalid_source_identity";
            var entry = await ResolveVersionSelectorAsync(config!, new(source), request).ConfigureAwait(false);
            if (entry is null) return VersionNotFoundResponse();
            var file = await GetVersionResponseFileAsync(config!, new(source), request, entry).ConfigureAwait(false);
            if (!await NativeHistoryCoreGateway.SetVersionPinAsync(config!.Id, new(source), entry.VersionId, important).ConfigureAwait(false))
                return VersionNotFoundResponse();
            var fields = new Dictionary<string, string?> { ["config"] = config!.Id, ["folder"] = folder.DisplayName,
                ["version_id"] = entry.VersionId.ToString(), ["file"] = file, ["important"] = important ? "true" : "false",
                ["message"] = I18n.Format(important ? "KnotLink_BackupMarkedImportant_Message" : "KnotLink_BackupUnmarkedImportant_Message", file) };
            BroadcastEvent(context, "mark_important", fields); BroadcastCommandLifecycle(context, "command_completed");
            return KnotLinkProtocolFormatter.FormatOk(context, fields);
        }
        #endregion

        #endregion
    }
}
