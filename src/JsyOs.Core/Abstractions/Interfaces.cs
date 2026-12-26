namespace JsyOs.Core.Abstractions;

using JsyOs.Core.Models;

public interface ILogService
{
    string CurrentLogPath { get; }
    void Info(string category, string message);
    void Warn(string category, string message);
    void Error(string category, string message, Exception? ex = null);
    IReadOnlyList<string> ReadRecentLines(int maxLines = 200);
}

public interface ISettingsService
{
    AppSettings Current { get; }
    Task<AppSettings> LoadAsync(CancellationToken ct = default);
    Task SaveAsync(AppSettings settings, CancellationToken ct = default);
    void ResetToDefaults();
}

public interface IProcessRunner
{
    Task<ProcessResult> RunAsync(
        string fileName, string arguments, string? workingDirectory = null,
        bool useOemCodePage = false, IProgress<string>? lineOutput = null, CancellationToken ct = default);
}

public interface IHardwareInspector
{
    Task<SystemOverview> InspectAsync(CancellationToken ct = default);
}

public interface IDiskInspector
{
    Task<IReadOnlyList<DiskInfo>> GetDisksAsync(CancellationToken ct = default);
}

public interface IBcdService
{
    Task<BcdStoreSnapshot> EnumerateAsync(string? storePath = null, CancellationToken ct = default);
    Task<string> ExportBackupAsync(string backupFilePath, string? storePath = null, CancellationToken ct = default);
}

public interface IWinPeService
{
    Task<IReadOnlyList<(string WimPath, string SdiPath, string Label)>> DiscoverLocalPeAssetsAsync(CancellationToken ct = default);
    Task<OperationPlan> PreviewProvisionAsync(WinPeProvisionRequest request, CancellationToken ct = default);
    Task<OperationResult> ProvisionAsync(WinPeProvisionRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<OperationResult> RemoveAsync(string loaderGuid, string? sdiGuid, string? storePath = null, bool dryRun = false, CancellationToken ct = default);
}

public interface ICatalogService
{
    Task<IReadOnlyList<CatalogItem>> LoadCatalogAsync(string? remoteOverrideUrl = null, CancellationToken ct = default);
}

public interface IResumableDownloader
{
    Task<OperationResult> DownloadAsync(
        CatalogItem item, string destinationPath, int threads, int minWatchdogKbps,
        int watchdogSeconds, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default);
}

public interface IImageDeployService
{
    Task<WimImageMetadata> InspectImageAsync(string imagePath, CancellationToken ct = default);
    string GenerateUnattendXml(string edition, string architecture, string computerName, string locale);
    Task<OperationPlan> PreviewDeploymentAsync(DeploymentRequest request, CancellationToken ct = default);
    Task<OperationResult> PrepareDeploymentAsync(DeploymentRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
}

public interface IUsbCreatorService
{
    Task<OperationPlan> PreviewAsync(UsbCreationRequest request, CancellationToken ct = default);
    Task<OperationResult> CreateAsync(UsbCreationRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
}

public interface ISystemBackupService
{
    Task<OperationPlan> PreviewBackupAsync(SystemBackupRequest request, CancellationToken ct = default);
    Task<OperationResult> BackupAsync(SystemBackupRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<OperationPlan> PreviewRestoreAsync(SystemRestoreRequest request, CancellationToken ct = default);
    Task<OperationResult> RestoreAsync(SystemRestoreRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
}

public interface IUserDataBackupService
{
    Task<OperationResult> BackupAsync(UserDataSelection selection, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<OperationResult> RestoreAsync(string backupRootDirectory, string? customRestoreRoot = null, bool overwriteExisting = true, bool dryRun = false, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
}

public interface IMctProductsXmlResolver
{
    Task<IReadOnlyList<ResolvedDownloadCandidate>> FetchCatalogAsync(string? xmlOrCabUrl = null, CancellationToken ct = default);
    IReadOnlyList<ResolvedDownloadCandidate> ParseProductsXml(string xmlContent);
}

public interface IMicrosoftIsoApiResolver
{
    Task<IReadOnlyList<ResolvedDownloadCandidate>> QueryAvailableEditionsAsync(string osFamily, string language = "Chinese (Simplified)", CancellationToken ct = default);
    Task<ResolvedDownloadCandidate?> ResolveDirectLinkAsync(string productEditionId, string skuId, string language = "Chinese (Simplified)", CancellationToken ct = default);
}

public interface IUupDumpResolver
{
    Task<IReadOnlyList<UupBuildSummary>> SearchBuildsAsync(string searchQuery, CancellationToken ct = default);
    Task<UupPackageResult> GetBuildFilesAsync(string updateId, string language = "zh-cn", string edition = "professional", CancellationToken ct = default);
}

public interface IMirrorSpeedProber
{
    Task<IReadOnlyList<MirrorProbeResult>> ProbeMirrorsAsync(
        IReadOnlyList<string> mirrorUrls,
        TimeSpan? perMirrorBudget = null,
        CancellationToken ct = default);
}

public interface IMirrorSubscriptionService
{
    Task<IReadOnlyList<MirrorSubscription>> LoadSubscriptionsAsync(CancellationToken ct = default);
    Task<MirrorSubscription> ImportFromFileAsync(string jsonFilePath, string? name = null, CancellationToken ct = default);
    Task<MirrorSubscription> ImportFromUrlAsync(string url, string? name = null, CancellationToken ct = default);
    Task RemoveSubscriptionAsync(string id, CancellationToken ct = default);
}

public interface IExternalToolManager
{
    Task<IReadOnlyList<ExternalToolStatus>> DetectAllAsync(CancellationToken ct = default);
    Task<ExternalToolStatus> DetectToolAsync(ExternalToolKind tool, CancellationToken ct = default);
    Task<OperationResult> InstallOrGuideToolAsync(ExternalToolKind tool, CancellationToken ct = default);
}

public interface IAria2DownloadEngine
{
    Task<OperationResult> DownloadAsync(
        IReadOnlyList<string> sourceUrlsOrMagnet,
        string destinationPath,
        string? expectedSha256,
        string? expectedMd5,
        int maxConnectionsPerServer = 8,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default);

    Task<OperationResult> DownloadWithHashesAsync(
        IReadOnlyList<string> sourceUrlsOrMagnet,
        string destinationPath,
        string? expectedSha256,
        string? expectedSha1,
        string? expectedMd5,
        int maxConnectionsPerServer = 8,
        IProgress<DownloadProgress>? progress = null,
        CancellationToken ct = default) =>
        DownloadAsync(sourceUrlsOrMagnet, destinationPath, expectedSha256, expectedMd5, maxConnectionsPerServer, progress, ct);
}

public interface IWinPeAcquisitionService
{
    Task<IReadOnlyList<CatalogItem>> GetOpenSourceWinPeCatalogAsync(CancellationToken ct = default);
    Task<OperationResult> AcquireOpenSourceWinPeAsync(CatalogItem item, string workspacePeDir, IProgress<DownloadProgress>? progress = null, CancellationToken ct = default);
    Task<OperationResult> DeriveFromLocalWinReAsync(string workspacePeDir, CancellationToken ct = default);
}

public interface IDiskGuidResolver
{
    Task<IReadOnlyList<DiskPartitionGuidInfo>> GetAllPartitionGuidsAsync(CancellationToken ct = default);
    Task<DiskPartitionGuidInfo?> ResolveByDriveLetterAsync(string driveLetterOrRoot, CancellationToken ct = default);
}

public interface IWinPePatcherService
{
    Task<OperationPlan> PreviewPatchAsync(PePatchRequest request, CancellationToken ct = default);
    Task<OperationResult> CopyAndInjectAsync(PePatchRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
}

public interface IWimImagingEngine
{
    Task<bool> IsWimlibAvailableAsync(CancellationToken ct = default);
    Task<OperationResult> ApplyImageAsync(string imagePath, int index, string applyDirectory, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<OperationResult> CaptureImageAsync(string sourceDirectory, string destWimPath, string imageName, BackupCompression compression, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<OperationResult> ExtractFileAsync(string imagePath, int index, string imageRelativeFile, string destDirectory, CancellationToken ct = default);
}

public interface IBootControlService
{
    Task<OperationPlan> PreviewBootOnceAsync(string bcdGuid, CancellationToken ct = default);
    Task<OperationResult> RebootToEntryAsync(string bcdGuid, bool dryRun, CancellationToken ct = default);
    Task<OperationPlan> PreviewRebootToFirmwareAsync(CancellationToken ct = default);
    Task<OperationResult> RebootToFirmwareAsync(bool dryRun, CancellationToken ct = default);
}

public interface IVhdxBootService
{
    Task<IReadOnlyList<VhdxEntryInfo>> DiscoverVhdxBootEntriesAsync(CancellationToken ct = default);
    Task<OperationPlan> PreviewInstallAsync(VhdxInstallRequest request, CancellationToken ct = default);
    Task<OperationResult> InstallAsync(VhdxInstallRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<OperationPlan> PreviewRemoveAsync(string bcdGuid, string? vhdxFilePath, CancellationToken ct = default);
    Task<OperationResult> RemoveAsync(string bcdGuid, string? vhdxFilePath, bool deleteFile, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
}

public interface IPowerService
{
    Task<ProcessResult> RebootNowAsync(bool toUefiFirmware, string? comment = null, CancellationToken ct = default);
}

public interface IPreflightDiagnosticsService
{
    Task<PreflightReport> RunAsync(string? targetPartitionRoot = null, string? targetSourceImagePath = null, int imageIndex = 1, CancellationToken ct = default);
}

public interface IQemuPreviewService
{
    Task<OperationPlan> PreviewLaunchAsync(QemuPreviewRequest request, CancellationToken ct = default);
    Task<OperationResult> LaunchAsync(QemuPreviewRequest request, bool dryRun, CancellationToken ct = default);
}

public interface IDirectDeployService
{
    string GenerateUnattendXml(UnattendOptions options);
    Task<OperationPlan> PreviewDirectDeployAsync(DeploymentRequest request, UnattendOptions? unattendOptions = null, bool formatTarget = false, CancellationToken ct = default);
    Task<OperationResult> DirectDeployAsync(DeploymentRequest request, UnattendOptions? unattendOptions, bool formatTarget, bool setOneTimeBoot, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
}

public interface IAutoModeService
{
    Task<AutoModeDetectionResult> DetectAsync(AppSettings settings, CancellationToken ct = default);
    AutoModeSafeDefaults GetSafeDefaults(AutoWorkflowKind workflow, AutoModeDetectionResult detection);
    string ComputeConfirmationToken(AutoModeExecutionRequest request);
    Task<OperationPlan> PreviewExecutionAsync(AutoModeExecutionRequest request, AppSettings settings, CancellationToken ct = default);
    Task<OperationResult> ExecuteAsync(AutoModeExecutionRequest request, AppSettings settings, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
}

public interface IOnlineImageResolver
{
    Task<IReadOnlyList<ResolvedDownloadCandidate>> FetchRecommendedImagesAsync(
        string? osFilter = null,
        string language = "zh-cn",
        CancellationToken ct = default);

    Task<ResolvedDownloadCandidate?> ResolveCatalogItemAsync(
        CatalogItem item,
        CancellationToken ct = default);
}

public interface IDriverBackupService
{
    Task<DriverBackupSummary?> InspectLatestBackupAsync(string workingDirectory, CancellationToken ct = default);
    Task<OperationPlan> PreviewBackupAsync(string destinationDir, CancellationToken ct = default);
    Task<OperationResult> BackupDriversAsync(string destinationDir, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
    Task<OperationPlan> PreviewRestoreAsync(string sourceDriverDir, string? offlineTargetRoot = null, CancellationToken ct = default);
    Task<OperationResult> RestoreDriversAsync(string sourceDriverDir, string? offlineTargetRoot, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
}

public interface IOneClickWinPeService
{
    Task<OperationPlan> PreviewEnterWinPeAsync(OneClickWinPeRequest request, CancellationToken ct = default);
    Task<OperationResult> EnterWinPeAsync(OneClickWinPeRequest request, bool dryRun, IProgress<OperationProgress>? progress = null, CancellationToken ct = default);
}

public interface IOfflineWindowsPatcher
{
    Task<OperationResult> ApplyOfflinePatchesAsync(OfflineOobePatchRequest request, bool dryRun, CancellationToken ct = default);
    Task<OperationResult> ExportWifiProfilesAsync(string destinationDir, bool dryRun, CancellationToken ct = default);
}
