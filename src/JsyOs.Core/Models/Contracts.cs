namespace JsyOs.Core.Models;

public sealed record SystemOverview(
    string OsName, string OsVersion, string BuildNumber, string Architecture, string SystemDrive,
    FirmwareMode FirmwareMode, bool? SecureBootEnabled,
    bool TpmPresent, bool TpmReady, string TpmVersion,
    bool EfiCa2011InDb, bool EfiCa2023InDb, bool EfiCa2011RevokedInDbx,
    string CpuName, int CpuCores, int CpuLogicalProcessors, long TotalRamBytes,
    string MotherboardModel, IReadOnlyList<string> GpuNames,
    string ActiveNicDescription, bool NetworkConnected, IReadOnlyList<string> Warnings);

public sealed record VolumeInfo(
    string DriveLetter, string Label, string FileSystem, string DriveType,
    long FreeBytes, long TotalBytes, string BitLockerStatus);

public sealed record PartitionInfo(
    int DiskNumber, int PartitionNumber, string DriveLetter, string PartitionType,
    string GptTypeGuid, long SizeBytes, long OffsetBytes, bool IsBoot, bool IsSystem, bool IsActive);

public sealed record DiskInfo(
    int DiskNumber, string FriendlyName, int BusType, string BusTypeName,
    PartitionStyle PartitionStyle, long SizeBytes, bool IsBoot, bool IsSystem,
    bool IsRemovable, string MediaType,
    IReadOnlyList<PartitionInfo> Partitions, IReadOnlyList<VolumeInfo> Volumes);

public sealed record BcdEntry(
    string Identifier, string EntryType, string Description,
    string Device, string OsDevice, string Path,
    string SdiDevice, string SdiPath, bool IsWinPe, bool AssetExistsOnDisk,
    string? ReferencedAssetPath);

public sealed record BcdStoreSnapshot(
    string? StorePath, string BootManagerDefault, int BootManagerTimeout,
    IReadOnlyList<string> DisplayOrder, IReadOnlyList<string> BootSequence,
    IReadOnlyList<BcdEntry> Entries);

public sealed record ImageIndexInfo(
    int Index, string Name, string DisplayName, string Edition,
    string Architecture, long TotalBytes, string CreatedTime);

public sealed record WimImageMetadata(
    string FilePath, ImageFormat Format, IReadOnlyList<ImageIndexInfo> Images,
    bool IsValid, string ValidationMessage);

public sealed record CatalogItem(
    string Id, string Title, string Category, string Architecture, string Version,
    long ExpectedSizeBytes, string ExpectedSha256, string? ExpectedMd5,
    string? DirectDownloadUrl, IReadOnlyList<string> MirrorUrls,
    string? OfficialPortalUrl, bool IsWinPe, string? ExpectedSha1 = null);

public sealed record DownloadProgress(
    string Url, long BytesReceived, long? TotalBytes, double SpeedKbps, double Percentage, string StatusMessage);

public sealed record OperationProgress(string Stage, double Percentage, string Message);

public sealed record OperationPlan(
    string OperationName, bool IsDestructive, bool DryRun,
    IReadOnlyList<string> PlannedCommands, IReadOnlyList<string> TargetPaths,
    IReadOnlyList<string> SafetyWarnings, bool CanExecute, string? BlockingReason);

public sealed record OperationResult(
    bool Success, string Summary, IReadOnlyList<string> ExecutedCommands,
    IReadOnlyList<string> ProducedArtifacts, string? ErrorDetail = null);

public sealed record WinPeProvisionRequest(
    string WimPath, string SdiPath, string MenuLabel, int TimeoutSeconds,
    BcdBootMode BootMode, string LoaderGuid, string SdiGuid, string? StorePath = null);

public sealed record DeploymentRequest(
    string SourceImagePath, int ImageIndex, string TargetPartitionRoot,
    string WorkingDirectory, bool ExportDrivers, bool InjectUnattend,
    bool InjectWin7NvmeUsb3, bool AutoUnlockBitLocker,
    string ComputerName = "WIN11-PC", string Locale = "zh-CN");

public sealed record UsbCreationRequest(
    int TargetDiskNumber, UsbPartitionLayout Layout, UsbFileSystem DataFileSystem,
    string VolumeLabel, string? PeWimPath, string? BootSdiPath,
    string? OsImagePath, bool IncludeCa2023Boot, string? StagingDirectory = null);

public sealed record SystemBackupRequest(
    string SourcePathOrVolume, string DestinationWimPath, string ImageName,
    BackupCompression Compression, bool UseWinPeOfflineHandoff, string WorkingDirectory);

public sealed record SystemRestoreRequest(
    string SourceImagePath, int ImageIndex, string TargetPathOrVolume,
    bool UseWinPeOfflineHandoff, string WorkingDirectory);

public sealed record UserDataSelection(
    bool IncludeDocuments, bool IncludeDesktop, bool IncludePublicDesktop,
    bool IncludeFavorites, IReadOnlyList<string> ExtraDirectories,
    string BackupRootDirectory, bool OverwriteExisting);

public sealed record ProcessResult(int ExitCode, string StandardOutput, string StandardError);

public sealed record MirrorProbeResult(
    string Url,
    string Label,
    bool IsReachable,
    bool SupportsRanges,
    long? ContentLengthBytes,
    double LatencyMs,
    double SpeedKbps,
    string? FailureReason = null);

public sealed record ResolvedDownloadCandidate(
    string Id,
    string Title,
    string Edition,
    string Architecture,
    string Language,
    string Version,
    DownloadSourceKind SourceKind,
    long ExpectedSizeBytes,
    string? ExpectedSha256,
    string? ExpectedSha1,
    string? ExpectedMd5,
    IReadOnlyList<string> MirrorUrls,
    IReadOnlyList<MirrorProbeResult> ProbedMirrors);

public sealed record MirrorSubscription(
    string Id,
    string Name,
    string? SourceUrl,
    bool Enabled,
    DateTime UpdatedUtc,
    IReadOnlyList<CatalogItem> Items);

public sealed record UupBuildSummary(
    string UpdateId,
    string Title,
    string Build,
    string Architecture,
    string CreatedUtc);

public sealed record UupDownloadFile(
    string FileName,
    string Url,
    long SizeBytes,
    string? Sha1,
    string? Sha256);

public sealed record UupPackageResult(
    UupBuildSummary Build,
    string Language,
    string Edition,
    IReadOnlyList<UupDownloadFile> Files,
    string? OneClickPackageUrl);

public sealed record DiskPartitionGuidInfo(
    int DiskNumber,
    int PartitionNumber,
    string DriveLetter,
    string VolumeGuidPath,
    PartitionStyle PartitionStyle,
    string DiskGuid,
    string PartitionGuid,
    uint MbrSignature,
    long OffsetBytes,
    long SizeBytes,
    string GptTypeGuid = "");

public sealed record PeTaskManifest(
    int SchemaVersion,
    string TaskId,
    string Mode,
    DateTime CreatedUtc,
    int CountdownSeconds,
    string TargetDiskGuid,
    string TargetPartitionGuid,
    int TargetDiskNumber,
    int TargetPartitionNumber,
    long TargetPartitionOffsetBytes,
    string TargetFallbackDrive,
    bool FormatTargetBeforeApply,
    string FormatFileSystem,
    string SourceDiskGuid,
    string SourcePartitionGuid,
    string SourceImageRelativePath,
    string SourceImageFallbackPath,
    int ImageIndex,
    string? EspDiskGuid,
    string? EspPartitionGuid,
    string? DriversRelativePath,
    string? UnattendRelativePath,
    string? BootRepairMode,
    bool AutoRebootAfterComplete,
    bool RemoveTempPeEntryOnComplete,
    string? PeBcdLoaderGuid,
    string? PeBcdSdiGuid,
    string? BackupDestinationDiskGuid = null,
    string? BackupDestinationPartitionGuid = null,
    string? BackupDestinationRelativePath = null,
    string? BackupCompression = null,
    string? BackupImageName = null,
    string? WifiProfilesRelativePath = null,
    bool SkipOobeStraightToDesktop = false,
    bool BypassWin11Requirements = true,
    bool ClassicContextMenu = false,
    bool DisableTelemetry = false,
    bool RemoveBloatware = false,
    bool DisableDefender = false,
    string? AssetsDiskGuid = null,
    string? AssetsPartitionGuid = null);

public sealed record PePatchRequest(
    string SourceWimPath,
    string SourceSdiPath,
    string WorkspacePeDirectory,
    string PeAgentExePath,
    PeTaskManifest? EmbeddedTaskManifest = null,
    string OutputWimFileName = "jsyos_pe_patched.wim");

public sealed record UnattendOptions(
    string Edition = "Professional",
    string Architecture = "amd64",
    string ComputerName = "WIN11-PC",
    string Locale = "zh-CN",
    string TimeZone = "China Standard Time",
    bool BypassWin11Requirements = true,
    bool SkipMicrosoftAccountAndForceLocalAdmin = true,
    string AdminUsername = "Admin",
    string AdminPassword = "",
    bool AutoLogonAdmin = false,
    bool DisableTelemetry = true,
    bool RemoveBloatware = false,
    bool SkipOobeStraightToDesktop = false,
    bool ClassicContextMenu = false,
    bool DisableDefender = false,
    bool PreserveWifiProfiles = false);

public sealed record VhdxInstallRequest(
    string VhdxFilePath,
    long MaxSizeGb,
    string SourceImagePath,
    int ImageIndex,
    string BootMenuLabel,
    string? UnattendXmlContent = null,
    string? DriversDirectory = null,
    bool SetOneTimeBootSequence = false);

public sealed record VhdxEntryInfo(
    string BcdGuid,
    string Description,
    string VhdxFilePath,
    bool FileExists);

public sealed record PeSignatureInfo(
    string FilePath,
    bool FileExists,
    bool IsSigned,
    string? Subject,
    string? Issuer,
    string? Thumbprint,
    IReadOnlyList<string> ChainSubjects,
    EfisSigningGeneration Generation,
    string Summary);

public sealed record PreflightCheckItem(
    string Code,
    DiagnosticSeverity Severity,
    string Title,
    string Detail,
    string Recommendation);

public sealed record PreflightReport(
    DateTime CheckedUtc,
    bool HasCriticalIssues,
    bool HasWarnings,
    IReadOnlyList<PreflightCheckItem> Items,
    PeSignatureInfo? HostBootmgfwSignature,
    PeSignatureInfo? TargetWinloadSignature);

public sealed record ExternalToolStatus(
    ExternalToolKind Tool,
    string ExecutableName,
    bool IsAvailable,
    string? ResolvedPath,
    string? VersionText,
    string SourceHint,
    string DownloadGuidanceUrl);

public sealed record QemuPreviewRequest(
    string? IsoOrWimPath,
    int? UsbPhysicalDiskNumber,
    bool UseUefiOvmf,
    int MemoryMb = 2048,
    int CpuCores = 2,
    string? OvmfCodePath = null);

public sealed record AutoDetectedImage(
    string FilePath,
    ImageFormat Format,
    long SizeBytes,
    DateTime LastWriteTimeUtc,
    string DisplayLabel,
    bool IsWinPe);

public sealed record AutoDetectedTargetVolume(
    string RootPath,
    int DiskNumber,
    string Label,
    string FileSystem,
    long FreeBytes,
    long TotalBytes,
    bool IsSystemOrBoot,
    PartitionStyle DiskPartitionStyle,
    string DisplayLabel);

public sealed record AutoModeDetectionResult(
    IReadOnlyList<AutoDetectedImage> OsImages,
    IReadOnlyList<AutoDetectedImage> PeAssets,
    IReadOnlyList<AutoDetectedTargetVolume> TargetVolumes,
    IReadOnlyList<DiskInfo> EligibleUsbDisks,
    string? RecommendedOsImagePath,
    string? RecommendedPeWimPath,
    string? RecommendedPeSdiPath,
    string? RecommendedTargetRoot,
    int? RecommendedUsbDiskNumber,
    IReadOnlyList<string> Diagnostics);

public sealed record AutoModeSafeDefaults(
    bool ExportDrivers,
    bool InjectUnattend,
    bool BypassWin11Requirements,
    bool ForceLocalAdmin,
    bool FormatTargetBeforeDeploy,
    bool IncludeCa2023Boot,
    UsbPartitionLayout UsbLayout,
    UsbFileSystem UsbFileSystem,
    BcdBootMode BcdBootMode,
    int BcdTimeoutSeconds,
    bool UseOfflineWinPeForSystemDrive);

public sealed record AutoModeExecutionRequest(
    AutoWorkflowKind Workflow,
    string? ImagePath,
    int ImageIndex,
    string? TargetRootOrFolder,
    int? TargetUsbDiskNumber,
    string? PeWimPath,
    string? PeSdiPath,
    AutoModeSafeDefaults Defaults,
    bool DryRun,
    bool ExplicitConfirmationAccepted,
    string? ConfirmationToken);

public sealed record DriverBackupSummary(
    string BackupDirectory,
    int InfCount,
    long TotalBytes,
    DateTime CreatedUtc,
    string OsCaption,
    string Architecture);

public sealed record OneClickWinPeRequest(
    string WorkspaceDirectory,
    string PeAgentExePath,
    string MenuLabel,
    int TimeoutSeconds,
    bool ForceRebuildPatchedPe = false,
    bool RebootImmediately = true,
    PeTaskManifest? EmbeddedTaskManifest = null);

public sealed record OfflineOobePatchRequest(
    string TargetWindowsRoot,
    UnattendOptions Unattend,
    string? WifiProfilesDirectory = null);
