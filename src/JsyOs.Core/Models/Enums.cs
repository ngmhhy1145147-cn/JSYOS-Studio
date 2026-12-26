namespace JsyOs.Core.Models;

public enum FirmwareMode { Unknown, LegacyBios, Uefi }
public enum PartitionStyle { Unknown, Raw, Mbr, Gpt }
public enum BcdBootMode { AddLast, AddFirst, OneTimeBootSequence, SetDefault }
public enum ImageFormat { Unknown, Iso, Wim, Esd, Gho }
public enum BackupCompression { None, Fast, Max }
public enum UsbPartitionLayout { SingleDualBoot, UefiPlusData, DualCa2011AndCa2023 }
public enum UsbFileSystem { Fat32, ExFat, Ntfs }
public enum UiTheme { Dark, Light, CompactClassic, HighContrastGraphite }
public enum AppMode { Full, Auto }
public enum AutoWorkflowKind { OsReinstall, WinPeProvision, UsbBootCreator, UserDataBackup }

public enum DownloadSourceKind
{
    Catalog,
    MctProductsXml,
    MicrosoftIsoApi,
    UupDump,
    CustomSubscription,
    ManualDirect,
    Magnet
}

public enum DownloadEngineKind
{
    BuiltInSwarm,
    Aria2c
}

public enum ExternalToolKind
{
    Aria2c,
    WimlibImagex,
    QemuSystemX86_64
}

public enum DiagnosticSeverity
{
    Info,
    Warning,
    Critical
}

public enum EfisSigningGeneration
{
    Unknown,
    Pca2011,
    UefiCa2023,
    Pca2026OrNewer,
    UnsignedOrCustom
}
