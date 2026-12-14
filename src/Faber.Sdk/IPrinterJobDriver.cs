namespace Faber.Sdk;

/// <summary>Optional scoped service for verified storage on the selected printer.</summary>
public interface IPrinterStorageDriver
{
    /// <summary>Discovers writable targets and the driver recommendation.</summary>
    Task<PrinterStorage> GetStorageAsync(CancellationToken cancellationToken);

    /// <summary>Reuses identical content or creates a free path and verifies the whole file before returning.</summary>
    Task<StoredPrintFile> StoreAsync(StorageRequest request, CancellationToken cancellationToken);
}

/// <summary>Target IDs and file suffixes supported by this device.</summary>
public sealed record StorageTarget(string Id, string Name, bool Available, string[] Writable, string[] Printable, string? Reason);

/// <summary>Storage discovery for one selected machine.</summary>
public sealed record PrinterStorage(string Recommended, StorageTarget[] Targets);

/// <summary>Source is a local immutable copy for this submission.</summary>
public sealed record StorageRequest(string Storage, string Source, string Name);

/// <summary>The exact verified device path, including any collision suffix.</summary>
public sealed record StoredPrintFile(string Path, bool Reused, string Outcome = "stored", string? Message = null);

/// <summary>Optional start and current-task control service.</summary>
public interface IPrinterJobDriver
{
    /// <summary>Discovers device-specific start options.</summary>
    Task<PrintOption[]> GetOptionsAsync(CancellationToken cancellationToken);

    /// <summary>Checks current state, selected plate, materials and merged options before storage.</summary>
    Task ValidateAsync(PrintRequest request, CancellationToken cancellationToken);

    /// <summary>Repeats preflight and starts at most once using the verified final path.</summary>
    Task<JobResult> StartAsync(PrintRequest request, StoredPrintFile stored, CancellationToken cancellationToken);

    /// <summary>Checks the current state and applies pause, resume or terminate at most once.</summary>
    Task<JobResult> ControlAsync(string action, CancellationToken cancellationToken);
}

/// <summary>One option with an optional driver default.</summary>
public sealed record PrintOption(ControlDescriptor Descriptor, string? DefaultValue);

/// <summary>A named option or one explicit sliced-filament to slot assignment.</summary>
public sealed record JobSetting(string Name, string Value);

/// <summary>Input to both preflights. Device-specific options are declared by the driver.</summary>
public sealed record PrintRequest(StorageRequest File, int? Plate, JobSetting[] Filaments, bool AllowColorMismatch, JobSetting[] Options, string? SubmissionId = null);

/// <summary>Evidence for one dispatch. Outcome is accepted, rejected, notSent or unknown.</summary>
public sealed record JobResult(string Outcome, string Message, string? DeviceTaskId = null, StartEvidence? Evidence = null, JobReadback? Readback = null);

/// <summary>Fresh state after a control receipt. Matches is unknown when identity or effect cannot be confirmed.</summary>
public sealed record JobReadback(string? State, string? DeviceTaskId, int[]? Skipped, int? PrintError, bool? Matches);

/// <summary>Bounded correlation evidence after acceptance for a driver-generated unique submission title.</summary>
public sealed record StartEvidence(string Title, string? PreviousDeviceTaskId);

/// <summary>Optional verified per-object operations on the current plate.</summary>
public interface IPrinterJobObjectDriver
{
    /// <summary>Reads objects from the active project, even when no local slice is available.</summary>
    Task<CurrentPlate> GetObjectsAsync(CancellationToken cancellationToken);

    /// <summary>Rechecks project ownership and skips only the selected object.</summary>
    Task<JobResult> SkipAsync(int objectId, CancellationToken cancellationToken);
}

/// <summary>A labeled object in the active plate.</summary>
public sealed record PrintObject(int Id, string Name, bool Skipped);

/// <summary>Optional original pick image and its pixel decoding rule.</summary>
public sealed record ObjectImage(string PngBase64, string Decoding);

/// <summary>Verified objects and optional pick image from the same task and plate.</summary>
public sealed record CurrentPlate(int Plate, PrintObject[] Objects, ObjectImage? Image, string? ImageUnavailableReason);
