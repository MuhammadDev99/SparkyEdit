namespace SparkyEdit.Features;

using System;

/// <summary>Stable package IDs matching SparkyEdit's 8 optional local AI workers.</summary>
public static class AiPackageId
{
    public const string Roto = "roto";
    public const string VocalIsolator = "vocal-isolator";
    public const string Depth = "depth";
    public const string Tts = "tts";
    public const string Transcribe = "transcribe";
    public const string ImageGen = "image-gen";
    public const string SlowMo = "slow-mo";
    public const string Verbatim = "verbatim";
}

/// <summary>PyTorch wheel index selected automatically from local GPU hardware and driver version.</summary>
public enum AiComputeProfile
{
    Cu128,
    Cu126,
    Cpu,
}

public enum AiHardwareStatus
{
    Detecting,
    NvidiaReady,
    NvidiaPascal,
    NvidiaDriverOld,
    CpuOnly,
}

public enum AiPackageState
{
    NotInstalled,
    Queued,
    Installing,
    Repairing,
    Paused,
    Installed,
    Failed,
}

public enum AiCompatLevel
{
    Ready,
    SlowFallback,
    Warning,
    Unsupported,
}

public sealed record AiHardwareInfo(
    AiHardwareStatus Status,
    string GpuName,
    double VramGb,
    double DriverVersion,
    double ComputeCap,
    AiComputeProfile Profile);

public sealed record AiCompatInfo(
    AiCompatLevel Level,
    string Badge,
    string Tooltip,
    bool CanInstall);

public sealed record AiWeightTarget(
    string Kind,
    string? RepoId = null,
    string? Filename = null,
    string? Url = null,
    string? LocalSubdir = null,
    string? DestRelativePath = null,
    string[]? IgnorePatterns = null,
    string[]? AllowPatterns = null);

public sealed record AiPackageSpec(
    string Id,
    string Title,
    string ModelName,
    string Description,
    string PythonVersion,
    double EstimatedSizeGb,
    double MinVramGb,
    bool NvidiaOnly,
    double MinComputeCap,
    string? RepoZipUrl,
    string[] RepoSysPathSubdirs,
    string[] TorchPackages,
    string[] PipPackages,
    AiWeightTarget[] Weights,
    string SmokeTestCode,
    string[] RequiredFiles,
    bool UsesRepoDir,
    string? GatedRepoId = null,
    string? PostInstallCode = null);

public sealed record AiInstallReceipt
{
    public required string PackageId { get; init; }
    public int SpecVersion { get; init; } = 1;
    public AiComputeProfile Profile { get; init; }
    public string PythonVersion { get; init; } = string.Empty;
    public string InstalledAtUtc { get; init; } = string.Empty;
    public long DiskBytes { get; init; }
    public bool HasRepoDir { get; init; }
}

public sealed record AiPackageSnapshot(
    string Id,
    AiPackageState State,
    double Progress,
    string StageText,
    string? ErrorText,
    string? LogPath,
    AiInstallReceipt? Receipt);
