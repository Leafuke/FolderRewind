using FolderRewind.Services;

namespace FolderRewind.Tests;

[TestClass]
public sealed class KnotLinkOnboardingTests
{
    [TestMethod]
    public async Task CompatibleServerIsReusedWithoutInstallerConsent()
    {
        var result = await KnotLinkOnboardingWorkflow.EnsureInstalledAsync(
            () => new("KnotLinkService.exe", "3.2.0.0", new Version(3, 2, 0, 0)),
            _ => throw new AssertFailedException("An installed server must not prompt for download."),
            _ => throw new AssertFailedException("An installed server must not download an installer."),
            (_, _) => throw new AssertFailedException("An installed server must not prompt for launch."),
            (_, _, _) => throw new AssertFailedException("An installed server must not launch an installer."),
            CancellationToken.None);

        Assert.AreEqual(IntegrationPreparationState.Ready, result.State);
    }

    [TestMethod]
    [DataRow(false, "PluginPreset_ExternalDownloadDeclined")]
    [DataRow(true, "PluginPreset_ExternalLaunchDeclined")]
    public async Task DecliningInstallerConsentStopsBeforeLaunch(bool allowDownload, string expectedMessage)
    {
        var downloaded = false;
        var result = await KnotLinkOnboardingWorkflow.EnsureInstalledAsync(
            () => new(null, null, null),
            _ => Task.FromResult(allowDownload),
            _ =>
            {
                downloaded = true;
                return Task.FromResult("setup.exe");
            },
            (_, _) => Task.FromResult(false),
            (_, _, _) => throw new AssertFailedException("The installer requires launch consent."),
            CancellationToken.None);

        Assert.AreEqual(allowDownload, downloaded);
        Assert.AreEqual(IntegrationPreparationState.Blocked, result.State);
        Assert.AreEqual(expectedMessage, result.MessageKey);
    }

    [TestMethod]
    public async Task RetryConnectsWithoutStartingTheRunningServiceAgain()
    {
        var starts = 0;
        var ready = false;
        Task<IntegrationPreparationResult> ConnectAsync() => KnotLinkOnboardingWorkflow.ConnectAsync(
            local: true,
            () => starts > 0,
            () =>
            {
                starts++;
                return true;
            },
            _ => Task.FromResult(ready),
            _ => Task.FromResult(true),
            CancellationToken.None);

        var timedOut = await ConnectAsync();
        ready = true;
        var connected = await ConnectAsync();

        Assert.AreEqual(IntegrationPreparationState.Blocked, timedOut.State);
        Assert.AreEqual(IntegrationPreparationState.Ready, connected.State);
        Assert.AreEqual(1, starts);
    }
}
