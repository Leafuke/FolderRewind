using FolderRewind.Models;
using FolderRewind.Services;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FolderRewind.ViewModels;

internal sealed class FolderTransferViewModel
{
    private readonly FolderTransferService _service = new(Path.Combine(ConfigService.ConfigDirectory, "folder-transfers"));
    public IEnumerable<CloudConnectionProfile> Profiles => ConfigService.CurrentConfig.CloudConnections.Where(p =>
        p.Scope == CloudConnectionScope.Shared && p.Access is CloudConnectionAccess.VerifiedReadable or CloudConnectionAccess.VerifiedWritable);
    public FolderTransferSend? Send { get; private set; }
    public FolderTransferOffer? Offer { get; set; }
    public CloudConnectionProfile? Profile { get; private set; }
    public string RemoteRoot => Profile?.VerificationEvidence is { Length: > 65 } v ? v[65..] : "";

    public void Select(CloudConnectionProfile? profile) { Profile = profile; Send = null; Offer = null; }
    public IEnumerable<FolderTransferSend> Pending => _service.Pending().Where(item =>
        Profile is { } p && item.Target.ProfileId == p.Id && item.Target.RemoteRoot == RemoteRoot);
    public void SelectPending(FolderTransferSend? value) => Send = value;

    private RcloneExecutionContext Open(bool write)
    {
        var profile = Profile ?? throw new InvalidOperationException(I18n.GetString("FolderTransfer_ChooseConnection"));
        var root = RemoteRoot;
        var executable = Path.IsPathFullyQualified(profile.ExecutablePath) ? profile.ExecutablePath : ConfigService.CurrentConfig.GlobalSettings.RcloneExecutablePath;
        var context = new RcloneExecutionContext(executable, profile.CredentialReference, profile.WorkingDirectory, root,
            ConfigService.RcloneTasksDirectory, CloudConnectionCatalog.IsManaged(profile.CredentialReference));
        var revision = profile.ProfileRevision;
        void RequireTarget()
        {
            var current = ConfigService.CurrentConfig.CloudConnections.SingleOrDefault(p => p.Id == profile.Id);
            if (current is null || current.Scope != CloudConnectionScope.Shared || current.ProfileRevision != revision
                || CloudConnectionResolver.VerifiedAccessEvidence(current, root, write) != context.TargetRevisionEvidence + "|" + root)
                throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        }
        try { RequireTarget(); context.TargetGuard = RequireTarget; return context; }
        catch { context.Dispose(); throw; }
    }

    public async Task<FolderTransferManifest> PrepareAsync(string source, CancellationToken token)
    {
        using var context = Open(true);
        var target = new FolderTransferTarget(Profile!.Id, Profile.ProfileRevision, context.RemoteRoot, context.RevisionEvidence);
        var prepared = await Task.Run(() => _service.PrepareAsync(source, target, token), token);
        Send = prepared.Send;
        return prepared.Manifest;
    }

    public async Task PublishAsync(CancellationToken token)
    {
        var send = Send ?? throw new InvalidOperationException(I18n.GetString("FolderTransfer_PrepareFirst"));
        using var context = Open(true);
        if (send.Target.ProfileRevision != Profile!.ProfileRevision || send.Target.ProfileId != Profile.Id)
            throw new InvalidOperationException(I18n.GetString("CloudSetup_ConnectionChanged"));
        using var dependency = await OpenListRuntimeService.AcquireForConnectionAsync(Profile.DependsOnLocalOpenList, token);
        await Task.Run(() => _service.PublishAsync(send.Id, send.Target, context, token), token);
        Send = null;
    }

    public async Task<IReadOnlyList<FolderTransferOffer>> BrowseAsync(string plainFolder, CancellationToken token)
    {
        using var context = Open(false);
        using var dependency = await OpenListRuntimeService.AcquireForConnectionAsync(Profile!.DependsOnLocalOpenList, token);
        return plainFolder.Length == 0 ? await FolderTransferService.ListAsync(context, token)
            : [await FolderTransferService.PreviewOrdinaryAsync(context, plainFolder, token)];
    }

    public async Task ReceiveAsync(string destination, CancellationToken token)
    {
        var offer = Offer ?? throw new InvalidOperationException(I18n.GetString("FolderTransfer_PreviewFirst"));
        using var context = Open(false);
        using var dependency = await OpenListRuntimeService.AcquireForConnectionAsync(Profile!.DependsOnLocalOpenList, token);
        await Task.Run(() => _service.ReceiveAsync(context, offer, destination, token), token);
    }
}
